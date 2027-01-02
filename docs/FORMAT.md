# Společný formát připojení

Závazný popis pro aplikaci pro Apple i pro Windows. Co se tu změní, musí se změnit na obou stranách a ve zkušebním souboru (`testing/export`).

## Pravidla pro změny

1. Pole, jehož neznalost by změnila, kam, kudy nebo s čím se připojení přihlásí, zvyšuje `schema` položky. Starší aplikace takovou položku neotevře ani nepřepíše.
2. Ostatní nová pole `schema` nemění. Aplikace pole, které nezná, při uložení **zachová**, a to i v záznamu pro synchronizaci a v exportu. Platí to pro všechny druhy položek. Hodnotu neznámého pole neposuzuje.
3. **Z importovaného souboru se neznámá pole nepřebírají.** Po aktualizaci by začala platit bez kontroly. Přepsání stávající položky importem neznámá pole stávající položky nechá.
4. Nový druh připojení (`kind`) `schema` nemění: starší aplikace ho nepřečte, ale ani nepoškodí.
5. `schema` obsahu exportu se kvůli přidaným polím ani druhům nezvyšuje, starší aplikace by odmítla celý soubor.

## Složka

Jeden soubor JSON na složku, `Folders/<UUID velkými písmeny>.json` vedle složky `Profiles`. Pro neznámý, poškozený a novější soubor platí stejná pravidla jako u připojení.

| Pole | Typ | Význam |
|---|---|---|
| `schema` | číslo | 1 |
| `id` | UUID | velkými písmeny |
| `name` | text | 1 až 60 znaků, bez mezer na krajích |
| `icon` | text | jméno z tabulky níže; neznámé se ukáže jako `folder` a při uložení zachová |
| `color` | text | jméno z tabulky níže; neznámé se ukáže jako `blue` a při uložení zachová |
| `parent` | UUID, nepovinné | nadřazená složka |
| `order` | číslo, nepovinné | ruční pořadí, viz níže |

Připojení má nepovinné pole `folder` (UUID). Složka, která neexistuje, znamená „bez složky“; pole se přitom nemaže.

**Úrovně.** Složky jdou vnořit nejvýš do osmi úrovní. Aplikace hlubší vnoření ani cyklus nedovolí uložit, ze synchronizace, importu nebo dvou zařízení naráz ale vzniknout může. Zobrazení se pak na všech zařízeních řídí stejně a soubory nemění:

1. Složka, jejíž `parent` neexistuje nebo je to ona sama, je na první úrovni.
2. V cyklu je na první úrovni složka s nejmenším `id` (porovnané jako text), ostatní visí pod ní podle svých `parent`.
3. Složka, která by po tom vyšla na devátou nebo hlubší úroveň, se ukáže na osmé, pod svým předkem ze sedmé úrovně.

Starší verze aplikací ukazují nejvýš tři úrovně a podle stejného pravidla dají hlubší složky na třetí. Soubory tím nezmění, dokud v nich uživatel něco nepřesune nebo nesmaže složku. Pak ale můžou uložit mělčí zařazení i hlubším podsložkám, kterých se uživatel nedotkl, a se synchronizací se přepíše na všech zařízeních. Hluboké složky proto vytvářej a importuj, až když je nová verze všude.

**Pořadí obsahu.** Ve složce jsou nejdřív podsložky, pak připojení. Na nejvyšší úrovni nejdřív složky, pak připojení bez složky.

**Smazání složky.** Podsložky a připojení se přesunou do nadřazené složky, pokud ji smazaná složka měla, a `order` se jim smaže. Složka z cyklu, která je podle bodu 2 na první úrovni, se nemění. Když nadřazená složka není, nic se nepřepisuje: jejich údaj ukazuje na neexistující složku, takže jsou na nejvyšší úrovni.

## Pořadí

`order` (celé číslo 0 až 2^53 − 1, u složky i připojení) platí mezi sourozenci stejného druhu, tedy mezi složkami se stejnou zobrazenou nadřazenou složkou a mezi připojeními ve stejné zobrazené složce. Jiná hodnota (text, desetinné, záporné nebo větší číslo) je totéž, jako by pole chybělo, a položku nezneplatní.

- Řadí se nejdřív položky s `order` vzestupně, při shodě podle názvu a pak `id`. Položky bez něj jsou za nimi podle názvu, jako dosud.
- Přesunutím dostane položka číslo uprostřed mezi sousedy. Když sousedé čísla nemají nebo mezi nimi není místo, očíslují se všichni sourozenci v pořadí, jak jsou vidět, po 1024. Ukládají se jen položky, kterým se číslo změnilo.
- Přesun do jiné složky přetažením na ni nebo z nabídky `order` smaže, takže položka skončí na konci.
- „Seřadit podle názvu“ `order` u všech sourozenců smaže.

## Oblíbené

Připojení má nepovinné pole `favorite`; jen hodnota `true` znamená oblíbené, jinak se pole neukládá. Oblíbené není složka: připojení zůstává ve své složce a navíc se ukáže v oddílu Oblíbené, kde se řadí vždy podle názvu. Jestli jsou vidět jen oblíbené, si pamatuje každé zařízení zvlášť a nepřenáší se to.

## Ikona a barva připojení

Připojení má nepovinná pole `icon` a `color` se stejnými jmény jako složka. Chybějící pole nebo hodnota, která není text, znamená ikonu nebo barvu podle druhu připojení. Neznámé jméno se ukáže stejně, jako by pole chybělo, a při uložení se zachová.

## Neověřovat server

Připojení druhu `ssh` a `windows` má nepovinné pole `skipsServerCheck`; jen hodnota `true` znamená, že aplikace přijme jakýkoli klíč serveru nebo certifikát, jinak se pole neukládá. U ostatních druhů se nepoužije. Tunelů se netýká. `schema` nemění: starší aplikace pole zachová a server dál ověřuje.

- **Import volbu nikdy nezapne,** ani z vlastního exportu. Připojení se uloží bez ní a souhrn to řekne. U stávajícího připojení ji přepsání nechá jen tehdy, když se nezměnil druh, adresa ani port.
- Když se při ukládání rozepsané úpravy potká cesta z jednoho zařízení (druh, adresa, port) s touhle volbou z druhého a tuhle dvojici neměla ani jedna strana, volba se odebere.

## Pokračování v tmux

Připojení druhu `ssh` má nepovinné pole `tmux`: název relace `tmux`, 1 až 32 znaků z `A–Z a–z 0–9 - _`. Chybějící pole znamená obyčejný terminál. Jiná hodnota, také z importu, je totéž, jako by pole chybělo, a připojení nezneplatní. U jiných druhů se pole nepoužije.

Název se dostane do příkazu na serveru, proto ho aplikace kontroluje ještě jednou těsně před odesláním.

## Webový odkaz

Připojení druhu `web` nemá relaci, otevře se v prohlížeči. Má povinné pole `url`: celá adresa `http` nebo `https`, nejvýš 2048 znaků, bez řídicích znaků, bez jména a hesla v adrese a s neprázdným serverem. S jinou adresou se připojení při importu přeskočí jako neplatné. Když `url` chybí nebo není text, je to nečitelná položka.

`host` a `port` se při uložení odvodí z `url` (bez portu 443 nebo 80), ostatní povinná pole mají obvyklé hodnoty: `username` prázdné, `pictureMode` `standard`, `sharesClipboard` `false`. Platí vždy `url`, neshodné `host` a `port` se jen ignorují. Odkaz nemá heslo, `login`, tunel ani klíč; když je v souboru má, nepoužijí se.

## Přístupové údaje

Účet, který může používat víc připojení a tunelů. Jeden soubor na položku, `Logins/<UUID>.json`, stejná pravidla jako u složek. Heslo v něm není.

| Pole | Typ | Význam |
|---|---|---|
| `schema` | číslo | 1 |
| `id` | UUID | |
| `name` | text | 1 až 60 znaků |
| `username` | text | 1 až 256 znaků |
| `importedKey` | UUID, nepovinné | importovaný SSH klíč; použije ho jen SSH |
| `usesDeviceKey` | ano/ne, nepovinné | klíč zařízení; na každém zařízení je jiný. Nejde spolu s `importedKey`, položka s obojím je neplatná |

Heslo je tajemství druhu `login` s `id` údajů a prázdným `server`. Je to jediné heslo, které nepatří jednomu serveru, protože ho uživatel připojením sám přiřadil. Patří ale účtu: když se `username` změní jinak než v okně, kde je vidět i pole pro heslo, přestává platit.

Připojení i tunel mají nepovinné pole `login` (UUID):

- Když údaje existují, platí jejich `username`, klíč i heslo a vlastní údaje připojení se nepoužijí ani se jimi nic nepřepíše. Jméno se do `username` připojení při uložení opíše.
- Když neexistují, platí `username` připojení a jeho vlastní hesla. Údaj `login` se nemaže.
- Smazání údajů: připojením a tunelům, které je používaly, se uloží jejich poslední `username` a `login` se odebere. Heslo k nim si aplikace vyžádá.
- Heslo jde jen tam, kam údaje někdo přiřadil. Když se při ukládání rozepsané úpravy potká cesta z jednoho zařízení (druh, adresa, port, `sshTunnel`) s `login` z druhého a tuhle dvojici neměla ani jedna strana, `login` se odebere a zůstane jméno. U tunelu totéž s adresou a portem.

## SSH tunel

Jeden soubor na položku, `Tunnels/<UUID>.json`.

| Pole | Typ | Význam |
|---|---|---|
| `schema` | číslo | 1 |
| `id` | UUID | |
| `name` | text | 1 až 60 znaků |
| `host` | text | povinná adresa SSH serveru |
| `port` | číslo | 1 až 65535 |
| `username` | text | účet; může být prázdný jen s `login` |
| `login` | UUID, nepovinné | přístupové údaje |
| `importedKey`, `usesDeviceKey` | nepovinné | jako u přístupových údajů |

Heslo tunelu je tajemství druhu `ssh` s `id` tunelu a serverem `host:port`. Připojení druhu `macScreenSharing` má nepovinné pole `sshTunnel` (UUID). Když se `host` tunelu rovná adrese připojení, tunel vede na `127.0.0.1` toho serveru.

**Tunel, který neexistuje, připojení zastaví** s vysvětlením. Aplikace se nikdy nepřipojí přímo místo tunelem.

### Převod starých tunelů

Starší připojení mají tunel přímo v sobě (`tunnel`: `host`, `port`, `username`; prázdný `host` znamená adresu připojení). Aplikace pro Apple ho při načtení, importu i příjmu ze synchronizace převede:

- `id` tunelu je prvních 16 bajtů SHA-256 z UTF‑8 textu `remoteapps-tunnel/1\n<host malými písmeny>\n<port>\n<username v NFC>`, s verzí 8 a variantou podle RFC 9562. Všechna zařízení tak ze stejného tunelu udělají jednu položku. Název je `host`.
- Heslo tunelu se z připojení přesune k tunelu, když tam žádné není nebo je uložené dřív, a teprve potom se z připojení odebere. Zůstane mu čas, kdy ho uživatel uložil. Zařízení se starší verzí totiž ukládá nové heslo k tunelu pořád k připojení.
- Převod není úprava uživatele: nesmí přebít novější změnu z jiného zařízení ani vrátit smazanou položku.

Aplikace pro Windows tunel zatím neumí. `tunnel`, `sshTunnel` i soubory tunelů zachovává a exportuje, připojit se přes ně odmítne.

## Verze připojení

Připojení s polem `login` nebo `sshTunnel` má `schema` 2, ostatní 1. Starší aplikace by odkazům nerozuměla a připojila by se bez tunelu, takhle takové připojení neotevře. Čtou se obě verze. Ostatní nová pole (`order`, `favorite`, `parent`) verzi nemění.

Se synchronizací má smysl používat odkazy, až když mají novou verzi všechna zařízení. Starší verze si připojení s odkazem nepřečte a nechá si svou dřívější podobu. Když ho v ní uživatel upraví a zařízení potom aktualizuje, je tahle podoba nejnovější a odkaz zmizí všude. Heslo zůstane v přístupových údajích a stačí je v připojení znovu vybrat. Okno, které údaje z připojení převezme, na to se zapnutou synchronizací upozorní.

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
  "logins": [ "přístupové údaje ve tvaru výše" ],
  "tunnels": [ "SSH tunely ve tvaru výše" ],
  "keys": [ { "id": "<UUID>", "name": "…", "algorithm": "ssh-ed25519", "publicKey": "<Base64>", "asksForPassphrase": false, "file": "<Base64 souboru s klíčem>", "passphrase": "…" } ]
}
```

- `folders`, `profiles`, `credentials` a `keys` jsou povinná, mohou být prázdná. `logins` a `tunnels` ve starších souborech chybí, to je totéž jako prázdné. Neznámá pole se ignorují.
- `kind`: `ssh` je heslo k SSH (připojení druhu `ssh`, nebo tunel k Macu), `screenSharing` je heslo k Macu i k Windows, `login` je heslo přístupových údajů. Pole `profile` je `id` toho, komu heslo patří: připojení, tunelu (`ssh`), nebo přístupových údajů (`login`, `server` je prázdný text).
- `server` je adresa a port malými písmeny tak, jak je aplikace ukládá u hesla. Heslo bez serveru se neexportuje, kromě druhu `login`.
- `passphrase` chybí, když ho uživatel neuložil nebo klíč heslo nemá.
- Klíč zařízení (`usesDeviceKey`) se **nikdy** neexportuje ani nesynchronizuje. Schválené klíče serverů a certifikáty také ne: na novém zařízení je uživatel ověří znovu.
- Export bez tajemství má `credentials` a `keys` prázdné; soubor je i tak zašifrovaný. S tajemstvím obsahuje všechny importované klíče, i ty, které žádné připojení nepoužívá.
- `algorithm` je jen informace, druh klíče říká veřejný klíč. Prázdná `passphrase` je totéž jako chybějící.

Meze, stejné v obou aplikacích:

| Údaj | Nejvýš |
|---|---|
| připojení, složky | 2000 a 2000 |
| přístupové údaje, tunely | 500 a 500 |
| klíče | 200 |
| název připojení a klíče | 500 znaků |
| název složky, přístupových údajů a tunelu | 60 znaků |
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
6. Stávající složka se přepíše jen při volbě přepsat. Složky se ukládají jen ty, které používá některé importované připojení, jejich nadřazené, a prázdné nové. Pro přístupové údaje a tunely platí totéž: ukládají se použité a nové, stávající se přepíší jen při volbě přepsat.
7. **Cizí soubor se nesmí dostat k uloženému heslu.** Připojení nebo tunel ze souboru se na přístupové údaje, které už v zařízení jsou, napojí jen tehdy, když soubor nese pro stejné `id` totéž jméno i heslo, nebo když tu stejná položka se stejným serverem ty údaje už používá. U připojení to znamená i stejný druh a stejný tunel, který soubor nevede jinam. Tunel, který v zařízení chybí a soubor ho přidává, je nová cesta. Tunel zapsaný přímo v připojení je stejný jako ten, na který by se převedl. Jinak se `login` odebere, zůstane jméno a uživatel se dozví, kolika položek se to týká. Odebere se i tehdy, když údaje po importu v zařízení nebudou. Přepsat stávající přístupové údaje smí soubor jen při volbě přepsat, a když se tím změní jméno a soubor heslo nenese, uložené heslo se smaže.
   - Údaje, které v zařízení nejsou, tam přesto můžou mít heslo, třeba po odinstalaci. Než se uloží, heslo s jejich `id` se smaže. Když to nejde, neuloží se. Smaže se jen v tomto zařízení a synchronizaci se to nehlásí: na iCloudu může být platné heslo a údaje k němu jen ještě nedorazily. Při sloučení se vrátí a přebije i to ze souboru.
   - Aplikace se synchronizací může údaje importovat dřív, než se o těch skutečných dozví z iCloudu. Při prvním sloučení proto od údajů ze souboru odpojí připojení a tunely, které na iCloudu stejně napojené nejsou, ledaže soubor znal heslo, které je na iCloudu, nebo tu uživatel uložil novější. U údajů, které na iCloudu heslo nemají, stačí, že soubor přinesl jejich SSH klíč se stejným `id` a veřejným klíčem. Odpojené připojení druhu `ssh` a tunel dostanou od údajů kromě jména i způsob přihlášení (`importedKey`, `usesDeviceKey`). Zbývá přijaté riziko: když skutečné údaje na iCloud zařízení dorazí až po prvním sloučení, připojení ze souboru u nich zůstane. Cizí soubor by k tomu musel znát jejich `id`.
8. Tunel ze souboru, který tu není, ale zdejší připojení na něj pořád ukazují (uživatel ho smazal), dostane nové `id` a odkazy v souboru se přepíšou. Jinak by cizí soubor těm připojením vrátil cestu přes svůj server. `id` si nechá, když soubor všechna ta připojení sám nese se stejným serverem, druhem a tunelem.
   - Nové `id` se počítá stejně jako při převodu starých tunelů, jen z textu `remoteapps-tunnel-copy/1\n<původní id velkými písmeny>\n<host malými písmeny>\n<port>\n<username v NFC>`. Když už ho v souboru něco má, počítá se znovu s ním místo původního. Další import tak tunel nepřidá podruhé.
   - Totéž `id` dostane tunel i tehdy, když na původní už nic neukazuje, ale pod novým tu tunel je nebo na něj ukazuje zdejší připojení.
   - Aplikace v náhledu i ve výsledku řekne, kterým zdejším připojením bude tunel chybět dál, i když se jeho kopie uložila. Uživatel ji v nich musí vybrat sám.
9. Pořadí ukládání: klíče, přístupové údaje, tunely, složky, připojení, hesla. Při chybě se ohlásí, co se uložit nepodařilo.
