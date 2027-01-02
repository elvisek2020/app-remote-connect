// Vyrobí tree-cases.json: zkušební případy stromu složek a pořadí podle docs/FORMAT.md. Výsledek počítá schválně prostým
// modelem, který s kódem aplikací nemá nic společného. Obě aplikace musí všechny případy projít.
//   node testing/export/tree-cases.mjs
//
// Případ: `folders` (id, name, parent?, order?) a `profiles` (id, name, host, folder?, order?) v náhodném pořadí na vstupu
// a `rows`, tedy řádky úplně rozbaleného seznamu shora dolů:
//   { "folder": id, "level": 1 až 8, "parent": id zobrazené nadřazené složky, nebo null }
//   { "profile": id, "in": id zobrazené složky, nebo null }
// Názvy jsou schválně bez diakritiky a neliší se jen velikostí písmen: v tom se řazení mezi jazyky a systémy rozchází.
import { writeFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

// Model

/** Kolik úrovní složek se nejvýš ukáže. */
const deepest = 8;

const compareText = (a, b) => (a < b ? -1 : a > b ? 1 : 0);

/** „Mac 2“ patří před „Mac 10“ a na velikosti písmen nezáleží. */
function compareNames(a, b) {
  const [left, right] = [a, b].map((name) => name.toLowerCase().match(/\d+|\D+/g) ?? []);
  for (let i = 0; i < Math.min(left.length, right.length); i++) {
    const areNumbers = /\d/.test(left[i]) && /\d/.test(right[i]);
    const order = areNumbers ? Number(left[i]) - Number(right[i]) : compareText(left[i], right[i]);
    if (order) return order;
  }
  return left.length - right.length;
}

function inOrder(items, title) {
  const numbered = items.filter((item) => item.order !== undefined), others = items.filter((item) => item.order === undefined);
  const byName = (a, b) => compareNames(title(a), title(b)) || compareText(a.id, b.id);
  return [...numbered.sort((a, b) => a.order - b.order || byName(a, b)), ...others.sort(byName)];
}

function rowsOf({ folders, profiles }) {
  const parentOf = (folder) => (folder.parent === folder.id ? undefined : folders.find((other) => other.id === folder.parent));
  /** Složka, od které se po nadřazených dá dojít zpátky k ní, je v cyklu. */
  const cycleOf = (folder) => {
    const visited = [folder];
    for (let next = parentOf(folder); next; next = parentOf(next)) {
      if (next === folder) return visited;
      if (visited.includes(next)) return null;
      visited.push(next);
    }
    return null;
  };
  const isTop = (folder) => !parentOf(folder) || (cycleOf(folder)?.every((other) => folder.id <= other.id) ?? false);
  /** Od nejvyšší úrovně až po složku samotnou. */
  const pathTo = (folder) => (isTop(folder) ? [folder] : [...pathTo(parentOf(folder)), folder]);
  const shown = new Map(folders.map((folder) => {
    const path = pathTo(folder);
    return [folder.id, path.length > deepest ? { level: deepest, parent: path[deepest - 2].id } : { level: path.length, parent: path.at(-2)?.id ?? null }];
  }));

  const rows = [];
  const add = (parent) => {
    for (const folder of inOrder(folders.filter((item) => shown.get(item.id).parent === parent), (item) => item.name)) {
      rows.push({ folder: folder.id, ...shown.get(folder.id) });
      add(folder.id);
    }
    const inside = profiles.filter((item) => (shown.has(item.folder) ? item.folder : null) === parent);
    for (const profile of inOrder(inside, (item) => item.name || item.host)) rows.push({ profile: profile.id, in: parent });
  };
  add(null);
  return rows;
}

// Případy

const id = (text) => `${text.toUpperCase().padStart(8, "0")}-0000-4000-8000-000000000000`;
const largest = Number.MAX_SAFE_INTEGER;
const folder = (key, name, parent, order) => ({ id: id(key), name, ...(parent === undefined ? {} : { parent: id(parent) }), ...(order === undefined ? {} : { order }) });
const profile = (key, name, inside, order) => ({
  id: id(key), name, host: "kiosk", ...(inside === undefined ? {} : { folder: id(inside) }), ...(order === undefined ? {} : { order }),
});
const chain = (length) => Array.from({ length }, (_, i) => folder(`${i + 1}`, `Uroven ${i + 1}`, i ? `${i}` : undefined));

const cases = [
  { name: "prázdno", folders: [], profiles: [] },
  { name: "jen připojení", folders: [], profiles: [profile("a", "Mac 10"), profile("b", "mac 2"), profile("c", "Mac 1")] },
  { name: "jen prázdná složka", folders: [folder("1", "Domov")], profiles: [] },
  { name: "bez názvu se řadí podle adresy", folders: [], profiles: [profile("a", "Zeta"), profile("b", ""), profile("c", "Alfa")] },
  { name: "podsložky před připojeními", folders: [folder("1", "Domov"), folder("2", "Zeta", "1")], profiles: [profile("a", "Alfa", "1"), profile("b", "Alfa 2"), profile("c", "Beta", "2")] },
  { name: "složka připojení neexistuje", folders: [folder("1", "Domov")], profiles: [profile("a", "Mac", "99"), profile("b", "Alfa", "1")] },
  { name: "nadřazená neexistuje", folders: [folder("1", "Domov", "99"), folder("2", "Alfa", "1")], profiles: [profile("a", "Mac", "2")] },
  { name: "sama v sobě", folders: [folder("1", "Domov", "1"), folder("2", "Alfa", "1")], profiles: [] },
  { name: "tři úrovně", folders: chain(3), profiles: [profile("a", "Mac", "3")] },
  { name: "čtyři úrovně", folders: chain(4), profiles: [profile("a", "Mac", "4"), profile("b", "Mac", "3")] },
  { name: "sedm úrovní", folders: chain(7), profiles: [profile("a", "Mac", "7"), profile("b", "Mac", "6")] },
  { name: "osm úrovní", folders: chain(8), profiles: [profile("a", "Mac", "8"), profile("b", "Mac", "7")] },
  { name: "devět úrovní", folders: chain(9), profiles: [profile("a", "Mac", "9"), profile("b", "Mac", "8"), profile("c", "Mac", "7")] },
  { name: "dvanáct úrovní", folders: chain(12), profiles: [profile("a", "Mac", "12")] },
  { name: "dvanáct úrovní v obráceném pořadí", folders: chain(12).reverse(), profiles: [profile("a", "Mac", "10")] },
  { name: "devět úrovní pod složkou, která neexistuje", folders: chain(9).map((item, i) => (i ? item : { ...item, parent: id("99") })), profiles: [profile("a", "Mac", "9")] },
  { name: "hluboké větve pod dvěma složkami druhé úrovně", folders: [folder("1", "A"), folder("2", "B", "1"), folder("3", "C", "1"), folder("4", "D", "2"), folder("5", "E", "4"), folder("6", "F", "5"), folder("7", "G", "3"), folder("8", "H", "7")], profiles: [] },
  { name: "hluboké větve pod dvěma složkami sedmé úrovně", folders: [...chain(6), folder("11", "B", "6"), folder("12", "C", "6"), folder("13", "D", "11"), folder("14", "E", "13"), folder("15", "F", "14"), folder("16", "G", "12"), folder("17", "H", "16")], profiles: [profile("a", "Mac", "15"), profile("b", "Mac", "17")] },
  { name: "čtvrtá úroveň se řadí pod třetí", folders: [...chain(3), folder("4", "Alfa", "3"), folder("5", "Zeta", "2", 5)], profiles: [] },
  { name: "devátá úroveň se řadí mezi osmé", folders: [...chain(8), folder("9", "Alfa", "8"), folder("10", "Zeta", "7", 5)], profiles: [] },
  { name: "cyklus dvou", folders: [folder("2", "Alfa", "1"), folder("1", "Beta", "2")], profiles: [profile("a", "Mac", "2")] },
  { name: "cyklus tří", folders: [folder("3", "Alfa", "1"), folder("1", "Beta", "2"), folder("2", "Gama", "3")], profiles: [] },
  { name: "cyklus pěti", folders: [folder("5", "A", "1"), folder("1", "B", "2"), folder("2", "C", "3"), folder("3", "D", "4"), folder("4", "E", "5")], profiles: [profile("a", "Mac", "2")] },
  { name: "cyklus osmi se právě vejde", folders: [folder("1", "A", "8"), ...chain(8).slice(1)], profiles: [profile("a", "Mac", "8")] },
  { name: "cyklus devíti je hlubší než osm úrovní", folders: [folder("1", "A", "9"), ...chain(9).slice(1)], profiles: [profile("a", "Mac", "9"), profile("b", "Mac", "1")] },
  { name: "hluboký ocas visící na cyklu", folders: [folder("1", "A", "3"), ...chain(11).slice(1)], profiles: [profile("a", "Mac", "11")] },
  { name: "ocas visící na cyklu", folders: [folder("9", "A", "8"), folder("8", "B", "9"), folder("1", "C", "9"), folder("2", "D", "1")], profiles: [] },
  { name: "ocas s menším číslem než cyklus", folders: [folder("2", "A", "3"), folder("3", "B", "2"), folder("1", "C", "2")], profiles: [] },
  { name: "dva cykly a složka mimo", folders: [folder("1", "A", "2"), folder("2", "B", "1"), folder("3", "C", "4"), folder("4", "D", "3"), folder("5", "Aa")], profiles: [] },
  { name: "nejmenší číslo je text s písmeny", folders: [folder("a0000000", "A", "9fffffff"), folder("9fffffff", "B", "f0000000"), folder("f0000000", "C", "a0000000")], profiles: [] },
  { name: "očíslované před ostatními", folders: [folder("1", "Alfa"), folder("2", "Beta", undefined, 2048), folder("3", "Gama", undefined, 1024)], profiles: [profile("a", "Alfa"), profile("b", "Beta", undefined, 7), profile("c", "Gama", undefined, 6)] },
  { name: "nula je platné číslo", folders: [], profiles: [profile("a", "Alfa", undefined, 1), profile("b", "Beta", undefined, 0), profile("c", "Aa")] },
  { name: "největší číslo", folders: [], profiles: [profile("a", "Alfa", undefined, largest), profile("b", "Beta", undefined, largest - 1), profile("c", "Aa")] },
  { name: "stejné číslo podle názvu", folders: [], profiles: [profile("a", "Mac 10", undefined, 5), profile("b", "mac 2", undefined, 5), profile("c", "Zeta", undefined, 4)] },
  { name: "stejné číslo i název podle id", folders: [], profiles: [profile("b", "Mac", undefined, 5), profile("9", "Mac", undefined, 5), profile("a", "Mac", undefined, 5)] },
  { name: "stejný název podle id", folders: [folder("b", "Domov"), folder("9", "Domov"), folder("a", "Domov")], profiles: [] },
  { name: "pořadí platí jen mezi sourozenci", folders: [folder("1", "A", undefined, 100), folder("2", "B", undefined, 1), folder("3", "C", "1", 1), folder("4", "D", "2", 2), folder("5", "E", "2", 1)], profiles: [profile("a", "Mac", "1", 1), profile("b", "Mac", "2", 900), profile("c", "Mac", "2", 100)] },
  { name: "pořadí v cyklu", folders: [folder("1", "Beta", "2", 9), folder("2", "Alfa", "1", 1), folder("3", "Gama", "1", 0), folder("4", "Delta")], profiles: [] },
  { name: "čísla vytlačená na osmou úroveň se míchají", folders: [...chain(7), folder("11", "C", "7", 10), folder("12", "D", "11", 5), folder("13", "E", "12", 20), folder("14", "F", "7")], profiles: [] },
  { name: "čísla ve čtyřech úrovních se nemíchají", folders: [folder("1", "A"), folder("2", "B", "1"), folder("3", "C", "2", 10), folder("4", "D", "3", 5), folder("5", "E", "4", 20), folder("6", "F", "2")], profiles: [] },
  { name: "připojení bez složky se míchají s osiřelými", folders: [], profiles: [profile("a", "Beta", "99", 5), profile("b", "Alfa"), profile("c", "Gama", undefined, 4)] },
];

/** Vždy stejná posloupnost, aby se soubor bez důvodu neměnil. */
let state = 20261231;
const random = (count) => {
  state = (Math.imul(state, 1103515245) + 12345) >>> 0;
  return Math.floor((state / 2 ** 32) * count);
};
const pick = (items) => items[random(items.length)];
const names = ["Mac 1", "mac 2", "Mac 10", "Mac 100", "Alfa", "beta", "Gama", "delta 3", "Delta 20", "Server", "server 2", "1 kus", "20 kusu", "Zeta"];
for (let number = 1; number <= 220; number++) {
  const folderCount = random(13), profileCount = random(13);
  const hex = () => (random(0x7fffffff) * 2 + random(2)).toString(16);
  const ids = [...new Set(Array.from({ length: folderCount + profileCount }, hex))];
  const folderIds = ids.slice(0, folderCount);
  // Málo různých čísel, aby jich bylo hodně stejných.
  const order = () => (random(2) ? {} : { order: pick([0, 1, 2, 1024, 2048, largest]) });
  const inside = (name) => (folderIds.length && random(4) ? { [name]: id(random(12) ? pick(folderIds) : hex()) } : {});
  cases.push({
    name: `náhodný ${number}`,
    folders: folderIds.map((key) => ({ id: id(key), name: pick(names), ...inside("parent"), ...order() })),
    profiles: ids.slice(folderCount).map((key) => ({ id: id(key), name: random(8) ? pick(names) : "", host: pick(["kiosk", "opice", "tiskarna"]), ...inside("folder"), ...order() })),
  });
}

// Náhodné stromy výš mají složek málo na to, aby byly hluboké. Tady každá visí hlavně na některé z posledních dvou.
for (let number = 1; number <= 60; number++) {
  const keys = Array.from({ length: 9 + random(12) }, (_, i) => (i + 1).toString(16));
  const order = () => (random(3) ? {} : { order: pick([0, 1, 1024]) });
  const folders = keys.map((key, i) => ({
    id: id(key), name: pick(names), ...(i && random(15) ? { parent: id(keys[Math.max(0, i - 1 - (random(5) ? 0 : 1))]) } : {}), ...order(),
  }));
  // V některých uzavřít cyklus.
  if (!random(3)) folders[0].parent = id(pick(keys));
  for (let i = folders.length - 1; i > 0; i--) {
    const other = random(i + 1);
    [folders[i], folders[other]] = [folders[other], folders[i]];
  }
  cases.push({
    name: `náhodný hluboký ${number}`, folders,
    profiles: Array.from({ length: random(6) }, (_, i) => ({ id: id(`a${i}`), name: pick(names), host: "kiosk", folder: id(pick(keys)), ...order() })),
  });
}

const lines = cases.map((item) => "    " + JSON.stringify({ ...item, rows: rowsOf(item) }));
writeFileSync(join(dirname(fileURLToPath(import.meta.url)), "tree-cases.json"), `{\n  "cases": [\n${lines.join(",\n")}\n  ]\n}\n`);
const statistics = cases.map(rowsOf).flat().reduce((all, row) => ({ ...all, [row.level ?? "připojení"]: (all[row.level ?? "připojení"] ?? 0) + 1 }), {});
console.log(`${cases.length} případů, řádky podle úrovně:`, statistics);
