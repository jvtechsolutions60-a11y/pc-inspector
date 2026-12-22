"""Tests du point de dépôt : python3 -m unittest test_depot_rapports (dans ce dossier)."""

import hashlib
import http.client
import os
import tempfile
import threading
import unittest
from http.server import ThreadingHTTPServer

import depot_rapports as d

CLE = "cle-essai-0123456789abcdefghij"
NUMERO = "PF2ABC12-20261129-1735-7Q4K"


class DepotTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.dossier = os.path.join(self.tmp.name, "rapports")
        os.makedirs(self.dossier)
        depot = d.Depot(self.dossier, {CLE: "julien"}, 1024 * 1024)
        self.serveur = ThreadingHTTPServer(("127.0.0.1", 0), d.gestionnaire(depot, "/depot"))
        threading.Thread(target=self.serveur.serve_forever, daemon=True).start()

    def tearDown(self):
        self.serveur.shutdown()
        self.serveur.server_close()
        self.tmp.cleanup()

    def envoyer(self, contenu=b"<html>rapport</html>", numero=NUMERO, fichier=None, cle=CLE, empreinte=None, chemin="/depot"):
        c = http.client.HTTPConnection("127.0.0.1", self.serveur.server_address[1], timeout=5)
        entetes = {"X-Rapport-Id": numero, "X-Fichier": fichier or numero + ".html",
                   "X-Sha256": empreinte or hashlib.sha256(contenu).hexdigest()}
        if cle:
            entetes["Authorization"] = "Bearer " + cle
        c.request("POST", chemin, body=contenu, headers=entetes)
        r = c.getresponse()
        return r.status, r.read().decode()

    def test_enregistre_dans_le_dossier_du_pc(self):
        self.assertEqual(self.envoyer()[0], 201)
        with open(os.path.join(self.dossier, "PF2ABC12", NUMERO + ".html"), "rb") as f:
            self.assertEqual(f.read(), b"<html>rapport</html>")
        with open(os.path.join(self.dossier, "recus.csv"), encoding="utf-8-sig") as f:
            lignes = f.read().splitlines()
        self.assertEqual(len(lignes), 2)
        self.assertIn("julien;" + NUMERO, lignes[1])

    def test_meme_rapport_renvoye_une_seule_copie(self):
        self.assertEqual(self.envoyer()[0], 201)
        self.assertEqual(self.envoyer(), (200, "déjà reçu"))

    def test_autre_contenu_meme_numero_refuse_sans_ecraser(self):
        self.envoyer()
        self.assertEqual(self.envoyer(b"autre")[0], 409)
        with open(os.path.join(self.dossier, "PF2ABC12", NUMERO + ".html"), "rb") as f:
            self.assertEqual(f.read(), b"<html>rapport</html>")

    def test_cle_absente_ou_fausse(self):
        self.assertEqual(self.envoyer(cle=None)[0], 401)
        self.assertEqual(self.envoyer(cle="mauvaise-cle-0123456789abcdef")[0], 401)
        self.assertEqual(os.listdir(self.dossier), [])

    def test_chemins_et_noms_refuses(self):
        self.assertEqual(self.envoyer(numero="../../etc-20261129-1735-7Q4K")[0], 400)
        self.assertEqual(self.envoyer(fichier="../" + NUMERO + ".html")[0], 400)
        self.assertEqual(self.envoyer(fichier=NUMERO + ".exe")[0], 400)
        self.assertEqual(self.envoyer(fichier="PF2ABC12-20261129-1735-AAAA.html")[0], 400)
        self.assertEqual(os.listdir(self.dossier), [])

    def test_fichier_abime(self):
        self.assertEqual(self.envoyer(empreinte="0" * 64)[0], 400)

    def test_trop_gros(self):
        self.assertEqual(self.envoyer(b"x" * (1024 * 1024 + 1))[0], 413)

    def test_rien_a_lire(self):
        c = http.client.HTTPConnection("127.0.0.1", self.serveur.server_address[1], timeout=5)
        c.request("GET", "/PF2ABC12/" + NUMERO + ".html")
        self.assertEqual(c.getresponse().status, 404)
        c = http.client.HTTPConnection("127.0.0.1", self.serveur.server_address[1], timeout=5)
        c.request("GET", "/sante")
        self.assertEqual(c.getresponse().status, 200)

    def test_pdf_accepte(self):
        self.assertEqual(self.envoyer(b"%PDF-1.7", fichier=NUMERO + ".pdf")[0], 201)

    def test_cles_courtes_ignorees(self):
        chemin = os.path.join(self.tmp.name, "cles.txt")
        with open(chemin, "w", encoding="utf-8") as f:
            f.write("# commentaire\njulien:" + CLE + "\ncourte:abc\n")
        self.assertEqual(d.lire_cles(chemin), {CLE: "julien"})


if __name__ == "__main__":
    unittest.main()
