#!/usr/bin/env python3
"""Point de dépôt des rapports JVTECH (PC Inspector, PC Maintenance).

Reçoit en POST les rapports envoyés par les logiciels (voir src/PcInspector/Report/ReportUpload.cs) et les range
dans un dossier du NAS :

    <DEPOT_DOSSIER>/<SERIE>/<NUMERO>.html|.pdf     un dossier par PC (numéro de série)
    <DEPOT_DOSSIER>/recus.csv                      une ligne par fichier reçu

Règles :
  - écoute en HTTP sur 127.0.0.1 seulement : le HTTPS est fait devant (Caddy, tunnel…), jamais d'accès en clair ;
  - clé d'envoi obligatoire (en-tête Authorization: Bearer …), une par technicien ou par clé USB, dans DEPOT_CLES
    (une ligne « nom:clé ») : une clé perdue se retire sans toucher aux autres ;
  - dépôt seulement : aucune adresse ne permet de lister ni de lire les rapports ;
  - numéro de rapport et nom de fichier contrôlés (pas de chemin), empreinte SHA-256 vérifiée, taille limitée ;
  - un fichier déjà reçu n'est jamais écrasé : même contenu → 200 « déjà reçu », autre contenu → 409.

Python 3.9 ou plus, sans paquet à installer.
"""

import csv
import hashlib
import hmac
import io
import os
import re
import sys
import tempfile
import threading
from datetime import datetime
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

# Même contrôle que ReportInfo.IsReportId dans les logiciels.
ID_RAPPORT = re.compile(r"^([A-Z0-9]{1,20})-[0-9]{8}-[0-9]{4}-[2-9A-HJKMNP-Z]{4}$")
EXTENSIONS = (".html", ".pdf")
SHA256 = re.compile(r"^[0-9a-f]{64}$")

_verrou = threading.Lock()


def lire_cles(chemin):
    """Fichier « nom:clé » (une par ligne, # pour un commentaire). Renvoie {clé: nom}."""
    cles = {}
    with open(chemin, encoding="utf-8") as f:
        for ligne in f:
            ligne = ligne.strip()
            if not ligne or ligne.startswith("#") or ":" not in ligne:
                continue
            nom, cle = (p.strip() for p in ligne.split(":", 1))
            if len(cle) >= 24:  # clé trop courte refusée : facile à deviner
                cles[cle] = nom
    return cles


class Depot:
    def __init__(self, dossier, cles, taille_max):
        self.dossier = os.path.realpath(dossier)
        self.cles = cles
        self.taille_max = taille_max

    def technicien(self, entete):
        if not entete or not entete.startswith("Bearer "):
            return None
        donnee = entete[len("Bearer "):].strip().encode()
        for cle, nom in self.cles.items():
            if hmac.compare_digest(cle.encode(), donnee):
                return nom
        return None

    def deposer(self, technicien, numero, fichier, empreinte, contenu):
        """Renvoie (code HTTP, message)."""
        correspond = ID_RAPPORT.match(numero or "")
        if not correspond:
            return HTTPStatus.BAD_REQUEST, "numéro de rapport invalide"
        nom, ext = os.path.splitext(fichier or "")
        if nom != numero or ext.lower() not in EXTENSIONS:
            return HTTPStatus.BAD_REQUEST, "nom de fichier invalide"
        if not SHA256.match(empreinte or ""):
            return HTTPStatus.BAD_REQUEST, "empreinte manquante"
        if hashlib.sha256(contenu).hexdigest() != empreinte:
            return HTTPStatus.BAD_REQUEST, "fichier abîmé pendant l'envoi"

        poste = os.path.join(self.dossier, correspond.group(1))
        cible = os.path.join(poste, numero + ext.lower())
        if os.path.dirname(os.path.realpath(cible)) != os.path.realpath(poste):
            return HTTPStatus.BAD_REQUEST, "nom de fichier invalide"

        with _verrou:
            if os.path.exists(cible):
                with open(cible, "rb") as f:
                    deja = hashlib.sha256(f.read()).hexdigest()
                if deja == empreinte:
                    return HTTPStatus.OK, "déjà reçu"
                return HTTPStatus.CONFLICT, "un autre fichier porte déjà ce numéro"
            os.makedirs(poste, mode=0o750, exist_ok=True)
            # Écrit à côté puis renommé : jamais de fichier à moitié écrit sous le bon nom.
            fd, temporaire = tempfile.mkstemp(dir=poste, prefix=".recu-")
            try:
                with os.fdopen(fd, "wb") as f:
                    f.write(contenu)
                    f.flush()
                    os.fsync(f.fileno())
                os.chmod(temporaire, 0o640)
                os.replace(temporaire, cible)
            except BaseException:
                if os.path.exists(temporaire):
                    os.remove(temporaire)
                raise
            self._noter(technicien, numero, os.path.basename(cible), len(contenu), empreinte)
        return HTTPStatus.CREATED, "enregistré"

    def _noter(self, technicien, numero, fichier, taille, empreinte):
        chemin = os.path.join(self.dossier, "recus.csv")
        nouveau = not os.path.exists(chemin)
        tampon = io.StringIO()
        ecriture = csv.writer(tampon, delimiter=";")
        if nouveau:
            ecriture.writerow(["reçu le", "technicien", "numéro", "fichier", "taille", "sha256"])
        ecriture.writerow([datetime.now().strftime("%Y-%m-%d %H:%M:%S"), technicien, numero, fichier, taille, empreinte])
        with open(chemin, "a", encoding="utf-8-sig" if nouveau else "utf-8", newline="") as f:
            f.write(tampon.getvalue())


def gestionnaire(depot, chemin_depot):
    class Gestionnaire(BaseHTTPRequestHandler):
        server_version = "JVTECH-Depot"
        sys_version = ""

        def _repondre(self, code, message):
            corps = message.encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", "text/plain; charset=utf-8")
            self.send_header("Content-Length", str(len(corps)))
            self.end_headers()
            self.wfile.write(corps)

        def do_GET(self):
            # Seule adresse en lecture : savoir si le service tourne (Uptime Kuma). Aucun rapport n'est lisible.
            if self.path == "/sante":
                self._repondre(HTTPStatus.OK, "ok")
            else:
                self._repondre(HTTPStatus.NOT_FOUND, "introuvable")

        def do_POST(self):
            if self.path != chemin_depot:
                self._repondre(HTTPStatus.NOT_FOUND, "introuvable")
                return
            technicien = depot.technicien(self.headers.get("Authorization"))
            if technicien is None:
                self._repondre(HTTPStatus.UNAUTHORIZED, "clé d'envoi refusée")
                return
            try:
                taille = int(self.headers.get("Content-Length", ""))
            except ValueError:
                self._repondre(HTTPStatus.LENGTH_REQUIRED, "taille manquante")
                return
            if taille <= 0 or taille > depot.taille_max:
                self._repondre(HTTPStatus.REQUEST_ENTITY_TOO_LARGE, "fichier vide ou trop gros")
                return
            contenu = self.rfile.read(taille)
            if len(contenu) != taille:
                self._repondre(HTTPStatus.BAD_REQUEST, "envoi interrompu")
                return
            code, message = depot.deposer(technicien, self.headers.get("X-Rapport-Id"), self.headers.get("X-Fichier"),
                                          (self.headers.get("X-Sha256") or "").lower(), contenu)
            self._repondre(code, message)

        def log_message(self, format, *args):
            # Journal sans la clé d'envoi (jamais dans l'adresse ni dans le journal).
            sys.stderr.write("%s %s\n" % (datetime.now().strftime("%Y-%m-%d %H:%M:%S"), format % args))

    return Gestionnaire


def main():
    dossier = os.environ.get("DEPOT_DOSSIER", "/donnees/rapports")
    cles = lire_cles(os.environ.get("DEPOT_CLES", "/config/cles.txt"))
    if not cles:
        sys.exit("Aucune clé d'envoi valide (24 caractères au moins) dans DEPOT_CLES : arrêt.")
    taille_max = int(os.environ.get("DEPOT_TAILLE_MAX_MO", "25")) * 1024 * 1024
    adresse = os.environ.get("DEPOT_ECOUTE", "127.0.0.1")
    port = int(os.environ.get("DEPOT_PORT", "8088"))
    chemin = os.environ.get("DEPOT_CHEMIN", "/depot")
    os.makedirs(dossier, mode=0o750, exist_ok=True)
    serveur = ThreadingHTTPServer((adresse, port), gestionnaire(Depot(dossier, cles, taille_max), chemin))
    print(f"Dépôt des rapports JVTECH : http://{adresse}:{port}{chemin} → {dossier} ({len(cles)} clé(s))", flush=True)
    serveur.serve_forever()


if __name__ == "__main__":
    main()
