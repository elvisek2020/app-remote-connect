# Společný formát připojení

Závazný popis pro aplikaci pro Apple i pro Windows. Co se tu změní, musí se změnit na obou stranách a ve zkušebním souboru (`testing/export`).

## Složka

Jeden soubor JSON na složku, `Folders/<UUID velkými písmeny>.json` vedle složky `Profiles`. Pro neznámý, poškozený a novější soubor platí stejná pravidla jako u připojení.

| Pole | Typ | Význam |
|---|---|---|
| `schema` | číslo | 1 |
| `id` | UUID | velkými písmeny |
| `name` | text | 1 až 60 znaků, bez mezer na krajích |
| `icon` | text | jméno z tabulky níže; neznámé se ukáže jako `folder` a při uložení zachová |
| `color` | text | jméno z tabulky níže; neznámé se ukáže jako `blue` a při uložení zachová |

Připojení má nové nepovinné pole `folder` (UUID). Složka, která neexistuje, znamená „bez složky“; pole se přitom nemaže. Složky se do sebe nevnořují. Řadí se podle názvu stejně jako připojení, připojení bez složky jsou poslední. Smazáním složky se připojení nemažou, jen se z ní uvolní.

Ikony: `folder`, `home`, `work`, `server`, `desktop`, `laptop`, `phone`, `tv`, `cloud`, `globe`, `network`, `terminal`, `code`, `storage`, `camera`, `lightbulb`, `wrench`, `gear`, `lock`, `key`, `star`, `heart`, `people`, `game`.

Barvy (světlý / tmavý režim): `blue` 0A66D8 / 4C9BFF, `teal` 0B7A8A / 3CC0D2, `green` 23803A / 4CC76A, `yellow` 946200 / F2C230, `orange` B8500A / FF9A45, `red` C22F2F / FF6B63, `pink` BF2F72 / FF77AE, `purple` 7A3FC4 / B98AFF, `brown` 80573A / C89B78, `gray` 5F6773 / A3ABB8.

## Exportovaný soubor

Přípona `.remoteapps`, UTF‑8 JSON, nejvýš 16 MB. Je vždy zašifrovaný heslem.

```json
{
  "format": "remoteapps-export",
  "version": 1,
  "kdf": { "name": "pbkdf2-hmac-sha256", "iterations": 600000, "salt": "<Base64, 16 bajtů>" },
  "cipher": { "name": "aes-256-gcm", "nonce": "<Base64, 12 bajtů>" },
  "data": "<Base64, šifrovaný obsah a za ním 16 bajtů značky>"
}
```

- Heslo se převede na Unicode NFC a UTF‑8, nic se z něj neořezává. Pro export musí mít aspoň 8 znaků.
- Klíč má 32 bajtů. Sůl a nonce jsou při každém exportu nové a náhodné.
- Ověřovaná data navíc (AAD) jsou ASCII text `remoteapps-export/1/pbkdf2-hmac-sha256/<iterations>/aes-256-gcm`.
- Import přijme 100 000 až 5 000 000 kol, sůl 16 až 64 bajtů, nonce přesně 12. Jiné hodnoty odmítne dřív, než začne počítat klíč.
- `version` vyšší než 1 znamená soubor z novější aplikace, ne poškozený soubor.
- Špatné heslo a porušený obsah nejde rozlišit; hlásí se jako „Heslo nesouhlasí, nebo je soubor poškozený.“

### Obsah po rozšifrování

```json
{
  "schema": 1,
  "folders": [ "složky ve tvaru výše" ],
  "profiles": [ "připojení ve tvaru, v jakém jsou v souborech" ],
  "credentials": [ { "profile": "<UUID>", "kind": "screenSharing", "username": "…", "password": "…", "server": "host:port" } ],
  "keys": [ { "id": "<UUID>", "name": "…", "algorithm": "ssh-ed25519", "publicKey": "<Base64>", "asksForPassphrase": false, "file": "<Base64 souboru s klíčem>", "passphrase": "…" } ]
}
```

- Všechna čtyři pole jsou povinná, mohou být prázdná. Neznámá pole se ignorují.
- `kind`: `ssh` je heslo k SSH (připojení druhu `ssh`, nebo tunel k Macu), `screenSharing` je heslo k Macu i k Windows.
- `server` je adresa a port malými písmeny tak, jak je aplikace ukládá u hesla. Heslo bez serveru se neexportuje.
- `passphrase` chybí, když ho uživatel neuložil nebo klíč heslo nemá.
- Klíč zařízení (`usesDeviceKey`) se **nikdy** neexportuje ani nesynchronizuje. Schválené klíče serverů a certifikáty také ne: na novém zařízení je uživatel ověří znovu.
- Export bez tajemství má `credentials` a `keys` prázdné; soubor je i tak zašifrovaný. S tajemstvím obsahuje všechny importované klíče, i ty, které žádné připojení nepoužívá.
- `algorithm` je jen informace, druh klíče říká veřejný klíč. Prázdná `passphrase` je totéž jako chybějící.

Meze, stejné v obou aplikacích:

| Údaj | Nejvýš |
|---|---|
| připojení, složky | 2000 a 2000 |
| klíče | 200 |
| název připojení a klíče | 500 znaků |
| název složky | 60 znaků |
| adresa | 255 znaků |
| účet | 256 znaků |
| `icon`, `color`, `windowsKeyboard` | 64 znaků |
| heslo, `passphrase` | 4096 bajtů UTF‑8 |
| odvození hesla ke klíči | 1000 kol bcrypt (OpenSSH), 2 000 000 kol PBKDF2 (PKCS#8) |

Počítají se znaky, jak je vidí uživatel (grafémy), a text má zároveň nejvýš 32 bajtů UTF‑8 na každý povolený znak. Řídicí znaky, konce řádků a znaky měnící směr textu se v názvu nahradí mezerou, jinde je údaj neplatný. `schema` je aspoň 1. Z krajů názvů, adres a účtů se ořezávají mezery včetně U+200B.

Export, který by se do mezí nevešel, skončí chybou, aby nevznikla záloha, kterou nejde otevřít. Klíč v PEM má Base64 po 64 znacích na řádek, delší řádky OpenSSL u zašifrovaných klíčů odmítá.

Rozdíly mezi aplikacemi u SSH klíčů. Klíč, který aplikace neotevře, se při importu přeskočí a jeho připojení přejdou na heslo:

- Aplikace pro Apple neotevře klíč OpenSSH zašifrovaný `chacha20-poly1305@openssh.com`, nešifrovaný klíč ECDSA se zkráceným bodem a PEM zašifrovaný jednoduchým DES, RC2 nebo RC4. U prvních dvou pomůže `ssh-keygen -p`, které soubor přepíše do běžné podoby.
- Aplikace pro Windows neotevře PEM zašifrovaný šifrou Camellia.

### Import

Obsah souboru je nedůvěryhodný, i když heslo sedí.

1. Celý obsah se načte a zkontroluje, než se cokoli uloží. Dvě položky se stejným `id` nebo nečitelná struktura znamenají odmítnutí celého souboru. Připojení nebo složka z novější verze, neznámý druh a klíč, který neprojde stejnou kontrolou jako ruční import, se přeskočí a uživatel se dozví, kolik toho bylo. Hesla neznámého druhu se přeskočí, i když je jich u jednoho připojení víc.
2. Uživatel uvidí, kolik je nových připojení a kolik jich tu už je (stejné `id`). U stávajících volí: nechat (výchozí), nebo přepsat.
3. Klíč se stejným veřejným klíčem, jaký už tu je, se znovu neukládá; `importedKey` v importovaných připojeních se přesměruje na ten stávající. Veřejný klíč se počítá ze souboru s klíčem, údaj v exportu musí souhlasit a soukromá část k němu musí patřit. Když klíč nejde bez hesla otevřít a heslo v souboru není, ověří se to, co jde přečíst bez něj.
4. Heslo se uloží, jen když jeho připojení se importuje, `server` odpovídá serveru toho připojení a účet jeho účtu (prázdný účet v připojení vyhoví každému; NFC a NFD jsou tentýž účet). Heslo, které v exportu chybí, se u stávajícího připojení nemaže, pokud ho neruší změna serveru, účtu nebo změna mezi `ssh` a ostatními druhy.
5. Připojení, jehož importovaný klíč v exportu ani v zařízení není, se uloží s přihlášením heslem. Když klíč s tím `id` v exportu je, ale neprošel kontrolou, smí ho zastoupit klíč v zařízení se stejným `id`, jen když se jeho veřejný klíč shoduje s `publicKey` z exportu.
6. Stávající složka se přepíše jen při volbě přepsat. Složky se ukládají jen ty, které používá některé importované připojení, a prázdné nové.
7. Pořadí ukládání: klíče, složky, připojení, hesla. Při chybě se ohlásí, co se uložit nepodařilo.
