// Vyrobí zkušební soubor podle docs/FORMAT.md nezávisle na obou aplikacích. Testy obou aplikací ho musí přečíst.
// Vedlejší sample.remoteapps je z doby před přístupovými údaji a tunely. Už se nemění, aby bylo jisté, že starší exporty jdou otevřít.
//   node testing/export/make.mjs            přepíše sample-2.remoteapps
//   node testing/export/make.mjs read <soubor> <heslo>   rozšifruje soubor a vypíše ho bez tajných částí
import { createCipheriv, createDecipheriv, pbkdf2Sync, randomBytes } from "node:crypto";
import { execFileSync } from "node:child_process";
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const here = dirname(fileURLToPath(import.meta.url));
const password = "Příliš žluťoučký kůň";
const aad = (iterations) => Buffer.from(`remoteapps-export/1/pbkdf2-hmac-sha256/${iterations}/aes-256-gcm`, "ascii");
const derive = (text, salt, iterations) => pbkdf2Sync(Buffer.from(text.normalize("NFC"), "utf8"), salt, iterations, 32, "sha256");

if (process.argv[2] === "read") {
  const file = JSON.parse(readFileSync(process.argv[3], "utf8"));
  const data = Buffer.from(file.data, "base64");
  const key = derive(process.argv[4], Buffer.from(file.kdf.salt, "base64"), file.kdf.iterations);
  const cipher = createDecipheriv("aes-256-gcm", key, Buffer.from(file.cipher.nonce, "base64"));
  cipher.setAAD(aad(file.kdf.iterations));
  cipher.setAuthTag(data.subarray(-16));
  const content = JSON.parse(Buffer.concat([cipher.update(data.subarray(0, -16)), cipher.final()]).toString("utf8"));
  // Podle jména pole, ne podle místa: tajemství se nesmí ukázat, ani kdyby se ocitlo jinde, než má být.
  const hide = { password: (value) => `(${value.length} znaků)`, file: (value) => `(${value.length} znaků)`, passphrase: () => "(uložené)" };
  console.log(JSON.stringify(content, (name, value) => typeof value === "string" && value !== "" && Object.hasOwn(hide, name) ? hide[name](value) : value, 2));
} else {
  const work = mkdtempSync(join(tmpdir(), "remoteapps-export-"));
  const makeKey = (name, passphrase) => {
    const path = join(work, name);
    execFileSync("ssh-keygen", ["-q", "-t", "ed25519", "-a", "16", "-N", passphrase, "-C", "zkouska", "-f", path]);
    return { file: readFileSync(path).toString("base64"), publicKey: readFileSync(`${path}.pub`, "utf8").split(" ")[1] };
  };
  const open = makeKey("open", ""), locked = makeKey("locked", "heslo ke klíči");
  rmSync(work, { recursive: true });
  const id = (number) => `00000000-0000-4000-8000-${String(number).padStart(12, "0")}`;
  // Odkazům z verze 2 by starší aplikace nerozuměla a připojila by se bez tunelu.
  const linked = (number, fields) => ({ ...profile(number, fields), schema: 2 });
  const profile = (number, fields) => ({ schema: 1, id: id(number), name: "", username: "", pictureMode: "standard", sharesClipboard: true, ...fields });
  const content = {
    schema: 1,
    folders: [
      { schema: 1, id: id(101), name: "Domácí síť", icon: "home", color: "green" },
      { schema: 1, id: id(102), name: "Servery", icon: "ikona-z-budoucna", color: "barva-z-budoucna" },
      // Pořadí pod složkou Servery: 104 a 103 podle čísel, 105 bez čísla až za nimi, i když by podle názvu byla první.
      { schema: 1, id: id(103), name: "Druhá podle čísla", icon: "server", color: "teal", parent: id(102), order: 2048 },
      { schema: 1, id: id(104), name: "První podle čísla", icon: "storage", color: "gray", parent: id(102), order: 1024 },
      { schema: 1, id: id(105), name: "Bez čísla", icon: "cloud", color: "pink", parent: id(102) },
      { schema: 1, id: id(106), name: "Třetí úroveň", icon: "folder", color: "blue", parent: id(103) },
      // Čtvrtá úroveň se ukáže na třetí, pod složkou 103.
      { schema: 1, id: id(107), name: "Čtvrtá úroveň", icon: "folder", color: "blue", parent: id(106) },
      // Cyklus: nahoře je složka s menším číslem.
      { schema: 1, id: id(108), name: "Cyklus dole", icon: "folder", color: "red", parent: id(109) },
      { schema: 1, id: id(109), name: "Cyklus nahoře", icon: "folder", color: "red", parent: id(108) },
      { schema: 1, id: id(110), name: "Nadřazená chybí", icon: "folder", color: "brown", parent: id(198) },
      { schema: 1, id: id(111), name: "Sama v sobě", icon: "folder", color: "brown", parent: id(111) },
    ],
    profiles: [
      profile(1, { kind: "macScreenSharing", name: "Mac ve sklepě", host: "Mac.local", port: 5900, username: "jiří", folder: id(101), pictureMode: "highPerformance" }),
      profile(2, { kind: "windows", name: "Účetní PC", host: "192.0.2.20", port: 3390, username: "FIRMA\\jana", folder: id(101), windowsKeyboard: "swapped", usesFullResolution: true }),
      profile(3, { kind: "ssh", name: "Server 10", host: "server.example", port: 2222, username: "tester", folder: id(102), importedKey: id(201) }),
      profile(4, { kind: "ssh", host: "server.example", port: 22, username: "tester", importedKey: id(202) }),
      profile(5, { kind: "macScreenSharing", name: "Přes tunel", host: "mac.example", port: 5901, username: "eva", tunnel: { host: "brana.example", port: 22, username: "tunel" }, folder: id(199) }),
      profile(6, { kind: "ssh", name: "Klíč zařízení", host: "2001:db8::1", port: 22, username: "tester", usesDeviceKey: true }),
      linked(7, { kind: "windows", name: "Firemní PC", host: "192.0.2.30", port: 3389, username: "FIRMA\\jana", login: id(301), folder: id(107), order: 2048, favorite: true }),
      linked(8, { kind: "ssh", name: "Server s údaji", host: "server2.example", port: 22, username: "tester", login: id(302), folder: id(107), order: 1024 }),
      linked(9, { kind: "macScreenSharing", name: "Mac za bránou", host: "10.0.0.5", port: 5900, username: "eva", login: id(303), sshTunnel: id(401), favorite: true }),
      // Tunel, který neexistuje: připojení se nesmí otevřít a nesmí se připojit napřímo.
      linked(10, { kind: "macScreenSharing", name: "Tunel chybí", host: "10.0.0.6", port: 5900, username: "eva", sshTunnel: id(499) }),
      // Údaje, které neexistují: zbývá vlastní účet a vlastní heslo.
      linked(11, { kind: "windows", name: "Údaje chybí", host: "192.0.2.31", port: 3389, username: "petr", login: id(399) }),
      // Starý tunel přímo k cílovému počítači. Ze stejného tunelu u dvou připojení má vzniknout jedna položka.
      profile(12, { kind: "macScreenSharing", name: "Starý tunel přímo", host: "Mac2.example", port: 5900, username: "eva", tunnel: { host: "", port: 22, username: "eva" }, order: 0 }),
      profile(13, { kind: "macScreenSharing", name: "Přes tentýž tunel", host: "mac3.example", port: 5900, username: "eva", tunnel: { host: "BRANA.example", port: 22, username: "tunel" }, favorite: false }),
    ],
    credentials: [
      { profile: id(1), kind: "screenSharing", username: "jiří", password: "héslo k Macu ✓", server: "mac.local:5900" },
      { profile: id(2), kind: "screenSharing", username: "FIRMA\\jana", password: "heslo k Windows", server: "192.0.2.20:3390" },
      { profile: id(3), kind: "ssh", username: "tester", password: "heslo k SSH", server: "server.example:2222" },
      { profile: id(5), kind: "screenSharing", username: "eva", password: "heslo přes tunel", server: "mac.example:5901" },
      { profile: id(5), kind: "ssh", username: "tunel", password: "heslo k tunelu", server: "brana.example:22" },
      // Patří jinému serveru, než na jaký připojení ukazuje: import ho nesmí uložit.
      { profile: id(4), kind: "ssh", username: "tester", password: "cizí heslo", server: "jiny.example:22" },
      { profile: id(301), kind: "login", username: "FIRMA\\jana", password: "společné heslo ž", server: "" },
      { profile: id(303), kind: "login", username: "eva", password: "heslo Evy", server: "" },
      // Patří jinému účtu, než jaký je v přístupových údajích: import ho nesmí uložit.
      { profile: id(304), kind: "login", username: "někdo jiný", password: "cizí společné heslo", server: "" },
      { profile: id(11), kind: "screenSharing", username: "petr", password: "vlastní heslo", server: "192.0.2.31:3389" },
      { profile: id(12), kind: "ssh", username: "eva", password: "heslo k přímému tunelu", server: "mac2.example:22" },
      { profile: id(402), kind: "ssh", username: "skok", password: "heslo k novému tunelu", server: "skok.example:2222" },
    ],
    logins: [
      { schema: 1, id: id(301), name: "Firemní účet", username: "FIRMA\\jana" },
      { schema: 1, id: id(302), name: "Servery", username: "tester", importedKey: id(201) },
      { schema: 1, id: id(303), name: "Eva", username: "eva", usesDeviceKey: true },
      { schema: 1, id: id(304), name: "Nepoužité", username: "karel" },
    ],
    tunnels: [
      { schema: 1, id: id(401), name: "Brána domů", host: "brana2.example", port: 22, username: "tester", login: id(302) },
      { schema: 1, id: id(402), name: "Skok", host: "skok.example", port: 2222, username: "skok", importedKey: id(202) },
    ],
    keys: [
      { id: id(201), name: "Klíč bez hesla", algorithm: "ssh-ed25519", publicKey: open.publicKey, asksForPassphrase: false, file: open.file },
      { id: id(202), name: "Klíč s heslem", algorithm: "ssh-ed25519", publicKey: locked.publicKey, asksForPassphrase: false, file: locked.file, passphrase: "heslo ke klíči" },
    ],
    "pole z budoucna": true,
  };
  const iterations = 600_000, salt = randomBytes(16), nonce = randomBytes(12);
  const cipher = createCipheriv("aes-256-gcm", derive(password, salt, iterations), nonce);
  cipher.setAAD(aad(iterations));
  const data = Buffer.concat([cipher.update(JSON.stringify(content), "utf8"), cipher.final(), cipher.getAuthTag()]);
  writeFileSync(join(here, "sample-2.remoteapps"), JSON.stringify({
    format: "remoteapps-export", version: 1,
    kdf: { name: "pbkdf2-hmac-sha256", iterations, salt: salt.toString("base64") },
    cipher: { name: "aes-256-gcm", nonce: nonce.toString("base64") },
    data: data.toString("base64"),
  }, null, 2) + "\n");
}
