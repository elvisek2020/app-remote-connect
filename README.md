# RemoteApps

Vlastní klient pro vzdálený přístup na Mac, iPad, iPhone a Windows. Umí Sdílení obrazovky macOS (VNC s přihlášením účtem Macu), Vzdálenou plochu Windows (RDP s přihlášením NLA) a SSH terminál. Připojení k Macu přes SSH tunel je zatím jen v aplikaci pro Apple. Aplikace pro Windows má vlastní [návod](windows/README.md). Co přijde dál, je v [docs/PLAN.md](docs/PLAN.md).

- **Složky:** připojení si roztřídíš do pojmenovaných složek s vlastní ikonou a barvou.
- **Export a import:** všechna připojení, složky, hesla a SSH klíče přeneseš v jednom souboru `.remoteapps` zašifrovaném heslem. Otevře ho aplikace pro Apple i pro Windows, [formát](docs/FORMAT.md) je společný.
- **Synchronizace přes iCloud:** iPhone, iPad a Mac si drží stejná připojení, složky, hesla a importované SSH klíče. Potřebuje zapnutou Klíčenku na iCloudu, zapíná se v nabídce na každém zařízení zvlášť a Windows ji nemá.

## Sestavení

Potřebuješ Xcode 27, `xcodegen` a Rust s cíli `aarch64-apple-ios` a `aarch64-apple-ios-sim`. Poprvé stáhni a sestav knihovny třetích stran:

```bash
vendor/bootstrap.sh
```

Pak knihovnu pro RDP, a znovu po každé změně ve složce `rdp`:

```bash
rdp/build.sh
```

Do souboru `apple/Local.xcconfig` (není v gitu) napiš svůj tým pro podepisování:

```
DEVELOPMENT_TEAM = XXXXXXXXXX
```

Pak vytvoř projekt a otevři ho:

```bash
cd apple && xcodegen generate && open RemoteApps.xcodeproj
```

Stačí i bezplatný tým, placené členství aplikace nepotřebuje: synchronizace jde přes Klíčenku na iCloudu, ne přes službu iCloud. Když sestavuješ úplně bez týmu, přidej do `apple/Local.xcconfig` prázdný řádek, který oprávnění ke Klíčence vypne. Synchronizace pak ohlásí, že iCloud není dostupný, všechno ostatní funguje dál:

```
APP_ENTITLEMENTS =
```

Schéma `RemoteApps` spustíš na Macu, v simulátoru i na zařízení.

Na tenhle Mac ji do složky Aplikace dá `apple/install.sh mac`. Do připojeného iPadu nebo iPhonu nahraje aplikaci tenhle skript, příprava zařízení a seznam ke zkoušce jsou v [docs/ZKOUSKA-IPAD.md](docs/ZKOUSKA-IPAD.md):

```bash
apple/install.sh
```

## Testy

```bash
cd apple/Packages/RemoteKit && swift test
```

Testy RDP a SSH terminálu potřebují Docker, server si spustí samy:

```bash
testing/rdp/app-test.sh
```

```bash
testing/ssh/test.sh
```

Ovládání na iPhonu a iPadu proti zkušebnímu Macu, v dočasných simulátorech:

```bash
testing/mac/ui-test.sh
```

Složky, export, import a zapnutí synchronizace v běžícím simulátoru, server nepotřebují. Nechají po sobě několik připojení, tak je pouštěj jen v simulátoru, kde nic svého nemáš:

```bash
cd apple && xcodebuild test -project RemoteApps.xcodeproj -scheme iOSUITests -destination "platform=iOS Simulator,name=iPhone 18 Pro" -only-testing:RemoteAppsUITests/LibraryUITests ARCHS=arm64 CODE_SIGN_IDENTITY=-
```

Testy převzatých balíčků spustí `vendor/test.sh`.

## Struktura

| Složka | Obsah |
|---|---|
| `apple/App` | Obrazovky aplikace |
| `apple/Packages/RemoteKit` | Profily, hesla, relace, vstup (`RemoteKit`) a plocha s obrazem (`RemoteSurface`) |
| `apple/Packages/RdpBackend` | Relace RDP ve Swiftu |
| `rdp` | Knihovna RDP v Rustu (`core`), nástroj na zkoušku přihlášení (`spike`) a [upravené knihovny](rdp/vendor/README.md) |
| `windows` | Aplikace pro Windows v C#, viz [README](windows/README.md) |
| `testing` | Zkušební servery: Mac, SSH, RDP, testy stránky terminálu a Wine pro okna Windows |
| `vendor/marionette` | Převzaté balíčky, viz [UPSTREAM.md](vendor/marionette/UPSTREAM.md) |
| `vendor/swiftterm` | Emulátor terminálu, viz [UPSTREAM.md](vendor/swiftterm/UPSTREAM.md) |
| `docs` | Zadání, plán, společný formát připojení a zkouška na iPadu |

## Bezpečnost

- K Macu se aplikace připojí jen přihlášením, při kterém Mac prokáže znalost hesla (SRP), a jen šifrovaně. Slabší přihlášení odmítne.
- K Windows se připojí jen přes NLA. Certifikát, který neověří systém, musíš schválit a heslo odejde až potom. Změněný certifikát spojení zablokuje.
- Hesla jsou jen v Klíčence, ve Windows ve Správci přihlašovacích údajů. Profily v `Application Support/RemoteApps` žádné heslo neobsahují.
- Hesla a importované SSH klíče opustí zařízení jen ve dvou případech, a o obou rozhoduješ ty: když zapneš synchronizaci, nebo když je vyexportuješ.
- Synchronizace posílá všechno (připojení, složky, hesla i importované klíče) přes Klíčenku na iCloudu, která obsah šifruje tak, že ho přečtou jen tvoje zařízení. Jestli je Klíčenka na iCloudu zapnutá, aplikace nepozná. Změny neohlašuje, takže je aplikace v popředí hledá každých 30 sekund.
- Hesla a klíče, které aplikace používá, jsou vždycky v Klíčence zařízení, se synchronizací i bez ní. Zapnutí je sloučí s iCloudem, vypnutí nic nemaže, ani tady, ani tam. U stejného připojení platí heslo uložené později, ale jinému serveru nebo účtu se nikdy nepošle.
- Co smažeš se zapnutou synchronizací, zmizí ze všech zařízení, která ji mají zapnutou. Co smažeš s vypnutou, to se po zapnutí z iCloudu vrátí. Když smažeš připojení a k němu jinde mezitím někdo uložil novější heslo, zmizí to heslo až po dni.
- Připojení a hesla, která přidáš importem, nepřebijí to, co už na iCloudu je; soubor může být starší. Smazané připojení import vrátí a stávající přepíše, jen když zvolíš Přepsat podle souboru.
- Když z Klíčenky na iCloudu zmizí všechno, co v ní aplikace měla, nejspíš se změnil účet. Synchronizace se zastaví a nic nenahraje ani nestáhne, dokud to nepotvrdíš nebo se původní obsah neobjeví.
- Export je vždy zašifrovaný heslem (AES-256-GCM, klíč z hesla přes PBKDF2 s 600 000 koly). Kdo má soubor i heslo, má přístup k tvým počítačům. Před exportem hesel a klíčů musíš na Apple zařízení potvrdit, že jsi to ty: Face ID, Touch ID nebo kódem. Zařízení bez kódu se nezeptá.
- Obsah importovaného souboru je nedůvěryhodný, i když heslo sedí. Heslo k jinému serveru nebo účtu se neuloží a klíče projdou stejnou kontrolou jako při ručním importu, včetně toho, že soukromá část patří k veřejné.
- Změněný klíč SSH serveru spojení zablokuje.
- SSH klíč zařízení vzniká v něm a jeho tajná část zůstává v jeho Klíčence. Nesynchronizuje se ani neexportuje, na server patří jen veřejný řádek. Stejně tak schválené klíče a certifikáty serverů: na novém zařízení je ověříš znovu.
- Ve Windows jsou SSH klíče v souborech zašifrovaných pro přihlášený účet Windows (DPAPI).
- Importovaný SSH klíč je na Apple zařízení v Klíčence. Klíč chráněný heslem zůstává zašifrovaný i v ní; heslo k němu se uloží, jen když to povolíš.
- Výstup SSH serveru je nedůvěryhodný: smí vložit text do schránky, ale ne z ní číst, a otevřít se z něj dá jen odkaz na web.
- Porty 5900 a 3389 nevystavuj do internetu. Používej místní síť, VPN nebo SSH tunel.

## Licence

Vlastní kód je pod licencí [MIT](LICENSE). Převzaté části mají svoje licence:

- `vendor` a `rdp/vendor`: licence je u každé složky.
- Soubory ve `windows` s řádkem `SPDX-License-Identifier: Apache-2.0` jsou přepsané z Marionette a platí pro ně [Apache-2.0](vendor/marionette/LICENSE-APACHE) a [NOTICE](vendor/marionette/NOTICE).
- Terminál xterm.js: [licence](windows/src/RemoteApps.Win/Terminal/web/LICENSES.txt).
- Všechno cizí, co je uvnitř programu pro Windows, vypisuje [THIRD_PARTY_LICENSES.md](windows/THIRD_PARTY_LICENSES.md).
