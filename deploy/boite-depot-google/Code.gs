/**
 * Boîte de dépôt des rapports JVTECH (Google Apps Script, application web).
 *
 * PC Inspector et PC Maintenance y envoient chaque rapport (HTML et PDF). Le script le range dans le Google Drive
 * du compte qui l'a déployé : « Rapports JVTECH / <numéro de série> / <numéro de rapport>.html|.pdf ».
 *
 * Dépôt seulement : aucune requête ne permet de lister, lire ou effacer un rapport. Un fichier déjà reçu n'est
 * jamais écrasé.
 *
 * Réglages (Paramètres du projet › Propriétés du script) :
 *   CLES    clés de dépôt acceptées, séparées par des virgules (une par compilation ou par technicien) ;
 *   DOSSIER (facultatif) identifiant du dossier racine ; sinon « Rapports JVTECH » est créé à la racine du Drive.
 *
 * Déploiement : Déployer › Nouveau déploiement › Application Web, « Exécuter en tant que : moi »,
 * « Qui a accès : tout le monde ». Mode d'emploi : docs/envoi-rapports.md.
 *
 * Requête : POST, corps JSON { cle, id, fichier, sha256, contenu (base64) }.
 * Réponse : JSON { status, message } (Apps Script répond toujours 200 : le vrai code est dans « status »).
 *   201 enregistré · 200 déjà reçu (même contenu) · 409 autre contenu sous ce numéro · 400 demande invalide ·
 *   403 clé refusée · 413 trop gros · 500 erreur.
 */

var RACINE = 'Rapports JVTECH';
var TAILLE_MAX = 25 * 1024 * 1024;
// Numéro de rapport : SERIE-AAAAMMJJ-HHMM-XXXX (voir ReportInfo.IsReportId).
var NUMERO = /^[A-Z0-9]{1,20}-[0-9]{8}-[0-9]{4}-[2-9A-HJKMNP-Z]{4}$/;

function doPost(e) {
  try {
    return repondre(deposer(e));
  } catch (err) {
    return repondre({ status: 500, message: 'erreur : ' + err });
  }
}

/** Une visite dans un navigateur ne montre rien d'utile. */
function doGet() {
  return repondre({ status: 200, message: 'ok' });
}

function deposer(e) {
  if (!e || !e.postData || !e.postData.contents) return { status: 400, message: 'demande vide' };
  if (e.postData.contents.length > TAILLE_MAX * 1.4) return { status: 413, message: 'fichier trop gros' };

  var d;
  try { d = JSON.parse(e.postData.contents); } catch (err) { return { status: 400, message: 'JSON illisible' }; }

  if (!cleAcceptee(String(d.cle || ''))) return { status: 403, message: 'clé refusée' };

  var id = String(d.id || '');
  var fichier = String(d.fichier || '');
  if (!NUMERO.test(id)) return { status: 400, message: 'numéro de rapport invalide' };
  if (fichier !== id + '.html' && fichier !== id + '.pdf') return { status: 400, message: 'nom de fichier invalide' };

  var octets;
  try { octets = Utilities.base64Decode(String(d.contenu || '')); } catch (err) { return { status: 400, message: 'contenu illisible' }; }
  if (octets.length === 0) return { status: 400, message: 'fichier vide' };
  if (octets.length > TAILLE_MAX) return { status: 413, message: 'fichier trop gros' };

  var sha = empreinte(octets);
  if (sha !== String(d.sha256 || '').toLowerCase()) return { status: 400, message: 'empreinte différente : fichier abîmé' };

  // Un seul dépôt à la fois : deux envois du même rapport ne créent pas deux dossiers ou deux fichiers.
  var verrou = LockService.getScriptLock();
  verrou.waitLock(30000);
  try {
    var serie = id.substring(0, id.indexOf('-'));
    var dossier = sousDossier(racine(), serie);
    var existants = dossier.getFilesByName(fichier);
    if (existants.hasNext()) {
      var deja = existants.next();
      return deja.getDescription().indexOf(sha) >= 0
        ? { status: 200, message: 'déjà reçu' }
        : { status: 409, message: 'un autre fichier porte ce numéro' };
    }
    var type = fichier.slice(-4) === '.pdf' ? 'application/pdf' : 'text/html';
    var nouveau = dossier.createFile(Utilities.newBlob(octets, type, fichier));
    nouveau.setDescription('Rapport ' + id + ' (SHA-256 ' + sha + ')');
    return { status: 201, message: 'enregistré' };
  } finally {
    verrou.releaseLock();
  }
}

/**
 * À lancer une fois depuis l'éditeur (bouton « Exécuter ») : crée une clé de dépôt si aucune n'existe et l'affiche
 * dans le journal d'exécution, pour la recopier dans le secret GitHub DEPOT_CLE.
 */
function creerCle() {
  var props = PropertiesService.getScriptProperties();
  var cles = String(props.getProperty('CLES') || '').trim();
  if (!cles) {
    cles = (Utilities.getUuid() + Utilities.getUuid()).replace(/-/g, '');
    props.setProperty('CLES', cles);
  }
  racine();
  Logger.log('Clé de dépôt (secret GitHub DEPOT_CLE) : ' + cles.split(',')[0].trim());
}

function cleAcceptee(cle) {
  if (cle.length < 20) return false;
  var cles = String(PropertiesService.getScriptProperties().getProperty('CLES') || '').split(',');
  for (var i = 0; i < cles.length; i++) {
    if (cles[i].trim().length >= 20 && cles[i].trim() === cle) return true;
  }
  return false;
}

function racine() {
  var props = PropertiesService.getScriptProperties();
  var id = props.getProperty('DOSSIER');
  if (id) {
    try { return DriveApp.getFolderById(id); } catch (err) { /* dossier supprimé : on le recrée */ }
  }
  // Dossier déjà là (créé par PC Inspector en mode « google-drive ») : on le réutilise.
  var trouves = DriveApp.getRootFolder().getFoldersByName(RACINE);
  var dossier = trouves.hasNext() ? trouves.next() : DriveApp.createFolder(RACINE);
  props.setProperty('DOSSIER', dossier.getId());
  return dossier;
}

function sousDossier(parent, nom) {
  var trouves = parent.getFoldersByName(nom);
  return trouves.hasNext() ? trouves.next() : parent.createFolder(nom);
}

function empreinte(octets) {
  return Utilities.computeDigest(Utilities.DigestAlgorithm.SHA_256, octets).map(function (b) {
    return ('0' + (b & 0xff).toString(16)).slice(-2);
  }).join('');
}

function repondre(objet) {
  return ContentService.createTextOutput(JSON.stringify(objet)).setMimeType(ContentService.MimeType.JSON);
}
