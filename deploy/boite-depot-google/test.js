// Tests de la boîte de dépôt avec un faux Google (Drive en mémoire) : node deploy/boite-depot-google/test.js
'use strict';
const fs = require('fs');
const path = require('path');
const vm = require('vm');
const crypto = require('crypto');
const assert = require('assert');

function fauxGoogle(cles) {
  const props = { CLES: cles };
  let n = 0;
  const dossiers = [];
  function dossier(nom, parent) {
    const d = {
      id: 'd' + n++, nom, parent, fichiers: [], sous: [],
      getId() { return this.id; },
      getFoldersByName(x) { const t = this.sous.filter(s => s.nom === x); return iter(t); },
      createFolder(x) { const s = dossier(x, this); this.sous.push(s); return s; },
      getFilesByName(x) { return iter(this.fichiers.filter(f => f.nom === x)); },
      createFile(blob) {
        const f = { nom: blob.nom, octets: blob.octets, desc: '', setDescription(t) { this.desc = t; }, getDescription() { return this.desc; } };
        this.fichiers.push(f); return f;
      },
    };
    dossiers.push(d);
    return d;
  }
  const racineDrive = dossier('Mon Drive', null);
  function iter(t) { let i = 0; return { hasNext: () => i < t.length, next: () => t[i++] }; }
  const ctx = {
    PropertiesService: { getScriptProperties: () => ({ getProperty: k => props[k] || null, setProperty: (k, v) => { props[k] = v; } }) },
    DriveApp: {
      createFolder: x => racineDrive.createFolder(x),
      getRootFolder: () => racineDrive,
      getFolderById: id => { const d = dossiers.find(x => x.id === id); if (!d) throw new Error('absent'); return d; },
    },
    LockService: { getScriptLock: () => ({ waitLock() {}, releaseLock() {} }) },
    Utilities: {
      base64Decode: s => { if (!/^[A-Za-z0-9+/=]*$/.test(s)) throw new Error('base64'); return Array.from(Buffer.from(s, 'base64')).map(b => (b << 24) >> 24); },
      computeDigest: (_, o) => Array.from(crypto.createHash('sha256').update(Buffer.from(o.map(b => b & 0xff))).digest()).map(b => (b << 24) >> 24),
      DigestAlgorithm: { SHA_256: 'sha256' },
      newBlob: (octets, type, nom) => ({ octets, type, nom }),
    },
    ContentService: { createTextOutput: t => ({ texte: t, setMimeType() { return this; } }), MimeType: { JSON: 'json' } },
  };
  vm.createContext(ctx);
  vm.runInContext(fs.readFileSync(path.join(__dirname, 'Code.gs'), 'utf8'), ctx);
  return { ctx, props, racineDrive };
}

const CLE = 'cle-de-depot-tres-longue-123456';
function envoi(g, champs) {
  const r = g.ctx.doPost({ postData: { contents: JSON.stringify(champs) } });
  return JSON.parse(r.texte);
}
function rapport(contenu, id = 'PF2ABC12-20261129-1735-7Q4K', ext = '.html') {
  const b = Buffer.from(contenu);
  return { cle: CLE, id, fichier: id + ext, sha256: crypto.createHash('sha256').update(b).digest('hex'), contenu: b.toString('base64') };
}

const g = fauxGoogle('autre-cle-tres-longue-0000000, ' + CLE);
assert.strictEqual(envoi(g, rapport('<html>é</html>')).status, 201);
const racine = g.racineDrive.sous[0];
assert.strictEqual(racine.nom, 'Rapports JVTECH');
assert.strictEqual(racine.sous[0].nom, 'PF2ABC12');
assert.strictEqual(Buffer.from(racine.sous[0].fichiers[0].octets.map(b => b & 0xff)).toString(), '<html>é</html>');
assert.strictEqual(envoi(g, rapport('<html>é</html>')).status, 200, 'déjà reçu');
assert.strictEqual(envoi(g, rapport('autre')).status, 409, 'jamais écrasé');
assert.strictEqual(envoi(g, rapport('pdf', 'PF2ABC12-20261129-1735-7Q4K', '.pdf')).status, 201);
assert.strictEqual(racine.sous.length, 1, 'un seul dossier par numéro de série');
assert.strictEqual(envoi(g, { ...rapport('x'), cle: 'mauvaise-cle-tres-longue-999999' }).status, 403);
assert.strictEqual(envoi(g, { ...rapport('x'), cle: '' }).status, 403);
assert.strictEqual(envoi(g, { ...rapport('x'), id: '../secret' }).status, 400);
assert.strictEqual(envoi(g, { ...rapport('x'), fichier: 'autre.exe' }).status, 400);
assert.strictEqual(envoi(g, { ...rapport('x'), sha256: '00' }).status, 400);
assert.strictEqual(g.ctx.doPost({ postData: { contents: 'pas du json' } }).texte.includes('400'), true);
assert.strictEqual(fauxGoogle('').ctx.doPost({ postData: { contents: JSON.stringify(rapport('x')) } }).texte.includes('403'), true, 'sans clé réglée, tout est refusé');
console.log('boîte de dépôt : tous les tests passent');
