# Envoi automatique des rapports au serveur JVTECH

But : un rapport de PC Inspector ou de PC Maintenance n'est plus jamais perdu avec la clé USB. Chaque rapport porte
un **numéro unique** et une copie part vers le serveur de l'atelier, en **HTTPS** (port 443, le seul presque
toujours ouvert chez les clients, mairies comprises). Si l'envoi échoue, il est retenté plus tard. Tant que la
copie n'est pas partie, elle reste aussi sur la clé.

## Numéro de rapport

`PF2ABC12-20261129-1735-7Q4K` = numéro de série du PC, date, heure, puis 4 caractères tirés au hasard (jamais 0, O,
1, I ou L, pour pouvoir le recopier à la main). Le numéro est imprimé en tête du rapport (« Rapport n° ») et sert
de nom de fichier sur le serveur, dans un dossier par PC :

```
rapports-jvtech/
  recus.csv                              une ligne par fichier reçu : date, technicien, numéro, taille, empreinte
  PF2ABC12/PF2ABC12-20261129-1735-7Q4K.html
  PF2ABC12/PF2ABC12-20261129-1735-7Q4K.pdf
```

## Côté logiciels

- Réglage : un fichier `envoi.ini` (modèle : `deploy/serveur-rapports/envoi.exemple.ini`) dans le dossier des
  réglages, c'est-à-dire `<clé>\JVTECH\Paramètres\envoi.ini` en mode clé USB. **Sans ce fichier, rien n'est envoyé**
  et les logiciels marchent comme avant.
- L'adresse doit commencer par `https://`. Une adresse `http://` ou `ftp://` est refusée : rien ne part en clair.
- Chaque rapport enregistré est copié dans `JVTECH\Paramètres\a-envoyer` (sur la clé), puis envoyé :
  - tout de suite après le bouton « Rapport » de PC Inspector (le résultat s'affiche en bas de la fenêtre) ;
  - après le rapport automatique de PC Maintenance et à la fin de la maintenance (le résultat va dans le journal) ;
  - avec `PcMaintenance.exe --rapport …` en ligne de commande.
- Pas d'Internet, serveur éteint, proxy bloquant : le fichier reste dans `a-envoyer`. L'envoi est **retenté à
  chaque lancement** de PC Inspector ou de PC Maintenance, où que ce soit (à l'atelier par exemple).
- Un fichier ne quitte la file que si le serveur confirme l'avoir. Le proxy de Windows est utilisé s'il existe.
- Tout est noté dans `rapport.log` (même dossier que les réglages).

## Côté serveur

Le dossier `deploy/serveur-rapports` contient tout le nécessaire :

| Fichier | Rôle |
|---|---|
| `depot_rapports.py` | Point de dépôt (Python 3, sans paquet à installer). Dépôt seulement : aucune adresse ne permet de lister ni de lire les rapports. |
| `test_depot_rapports.py` | Tests : `python3 -m unittest test_depot_rapports` dans ce dossier. |
| `compose.yaml` | Lancement avec Docker (application TrueNAS, ou VM/LXC Proxmox) : le dépôt et Caddy, qui fait le HTTPS avec un certificat Let's Encrypt. |
| `Caddyfile` | Adresse publique du dépôt, à remplacer par le vrai sous-domaine. |
| `cles.exemple.txt` | Modèle du fichier des clés d'envoi (`cles.txt`, jamais dans Git ni dans Notion). |

Contrôles faits par le serveur : clé d'envoi (une par technicien ou par clé USB), forme du numéro et du nom de
fichier (aucun chemin possible), empreinte SHA-256 (fichier abîmé refusé), taille (25 Mo au plus). Un fichier déjà
reçu n'est jamais écrasé : même contenu → « déjà reçu », autre contenu → refusé (409) ; le logiciel met alors son
fichier de côté dans `a-envoyer\refuses` au lieu de le renvoyer sans fin.

### Mise en route (à faire une fois)

1. Créer un sous-domaine (ex. `rapports.<domaine>`) qui pointe vers l'adresse IP de la box de l'atelier.
2. Sur la box : rediriger les ports 443 et 80 vers le serveur qui lance Docker, et rien d'autre.
3. Sur TrueNAS : créer le dataset des rapports (ex. `sauvegardes/rapports-jvtech`) et un compte dédié qui en est
   propriétaire (le `user:` de `compose.yaml`).
4. Créer une clé par clé USB : `python3 -c "import secrets; print(secrets.token_urlsafe(32))"`, l'ajouter dans
   `cles.txt`, et la mettre dans `envoi.ini` sur la clé USB correspondante.
5. Lancer `docker compose up -d`, puis vérifier `https://rapports.<domaine>/sante` (réponse « ok »). Cette adresse
   peut être surveillée par Uptime Kuma.

### Clé USB perdue

1. Retirer la ligne de cette clé dans `cles.txt` et redémarrer le service : la clé perdue ne peut plus rien
   déposer. Elle n'a jamais permis de lire les rapports.
2. Les rapports déjà envoyés sont sur le serveur : chercher le numéro de série du PC dans `rapports-jvtech/`.
3. Les rapports restés dans `a-envoyer` (envoi jamais réussi) sont perdus avec la clé. La clé contient des données
   personnelles (nom du client, nom et e-mail de l'utilisateur) : noter l'incident (RGPD, registre des violations).

## Données personnelles

Les rapports contiennent le nom du client, le nom et l'e-mail de l'utilisateur Windows, et le numéro de série. Ils
restent sur le serveur de l'atelier (pas de service tiers). Conservation : même règle que les rapports sur la clé
(voir `donnees-et-conservation.md` : durée de la garantie, puis 3 ans au plus).
