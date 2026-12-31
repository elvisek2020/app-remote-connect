// Vyrobí zkušební soubor podle docs/FORMAT.md nezávisle na obou aplikacích. Testy obou aplikací ho musí přečíst.
//   node testing/export/make.mjs            přepíše sample.remoteapps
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
  for (const item of content.credentials) item.password = `(${item.password.length} znaků)`;
  for (const item of content.keys) { item.file = `(${item.file.length} znaků)`; if (item.passphrase) item.passphrase = "(uložené)"; }
  console.log(JSON.stringify(content, null, 2));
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
  const profile = (number, fields) => ({ schema: 1, id: id(number), name: "", username: "", pictureMode: "standard", sharesClipboard: true, ...fields });
  const content = {
    schema: 1,
    folders: [
      { schema: 1, id: id(101), name: "Domácí síť", icon: "home", color: "green" },
      { schema: 1, id: id(102), name: "Servery", icon: "ikona-z-budoucna", color: "barva-z-budoucna" },
    ],
    profiles: [
      profile(1, { kind: "macScreenSharing", name: "Mac ve sklepě", host: "Mac.local", port: 5900, username: "jiří", folder: id(101), pictureMode: "highPerformance" }),
      profile(2, { kind: "windows", name: "Účetní PC", host: "192.0.2.20", port: 3390, username: "FIRMA\\jana", folder: id(101), windowsKeyboard: "swapped", usesFullResolution: true }),
      profile(3, { kind: "ssh", name: "Server 10", host: "server.example", port: 2222, username: "tester", folder: id(102), importedKey: id(201) }),
      profile(4, { kind: "ssh", host: "server.example", port: 22, username: "tester", importedKey: id(202) }),
      profile(5, { kind: "macScreenSharing", name: "Přes tunel", host: "mac.example", port: 5901, username: "eva", tunnel: { host: "brana.example", port: 22, username: "tunel" }, folder: id(199) }),
      profile(6, { kind: "ssh", name: "Klíč zařízení", host: "2001:db8::1", port: 22, username: "tester", usesDeviceKey: true }),
    ],
    credentials: [
      { profile: id(1), kind: "screenSharing", username: "jiří", password: "héslo k Macu ✓", server: "mac.local:5900" },
      { profile: id(2), kind: "screenSharing", username: "FIRMA\\jana", password: "heslo k Windows", server: "192.0.2.20:3390" },
      { profile: id(3), kind: "ssh", username: "tester", password: "heslo k SSH", server: "server.example:2222" },
      { profile: id(5), kind: "screenSharing", username: "eva", password: "heslo přes tunel", server: "mac.example:5901" },
      { profile: id(5), kind: "ssh", username: "tunel", password: "heslo k tunelu", server: "brana.example:22" },
      // Patří jinému serveru, než na jaký připojení ukazuje: import ho nesmí uložit.
      { profile: id(4), kind: "ssh", username: "tester", password: "cizí heslo", server: "jiny.example:22" },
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
  writeFileSync(join(here, "sample.remoteapps"), JSON.stringify({
    format: "remoteapps-export", version: 1,
    kdf: { name: "pbkdf2-hmac-sha256", iterations, salt: salt.toString("base64") },
    cipher: { name: "aes-256-gcm", nonce: nonce.toString("base64") },
    data: data.toString("base64"),
  }, null, 2) + "\n");
}
