# RemoteApps

Vlastní klient pro vzdálený přístup na Mac, iPad, iPhone a Windows. Umí čtyři druhy připojení:

- **Remote Desktop:** Vzdálená plocha Windows (RDP s přihlášením NLA).
- **VNC / Apple Sharing:** Sdílení obrazovky macOS (VNC s přihlášením účtem Macu). Jiné servery VNC zatím ne.
- **Terminal / SSH:** terminál a soubory na serveru.
- **Web:** odkaz, který se otevře ve výchozím prohlížeči.

Aplikace pro Windows má vlastní [návod](windows/README.md). Co přijde dál, je v [docs/PLAN-2027.md](docs/PLAN-2027.md).

Kromě připojování umí:

- **Hledání a rychlé připojení:** nad seznamem hledáš podle názvu, adresy i složky (⌘F) a první výsledek připojí Enter. Adresu, kterou uloženou nemáš, napíšeš do Rychlého připojení (⌘K), třeba `jana@server.example:22`. Připojení se neuloží, dokud si ho sám nepřidáš do seznamu, a heslo nikdy.
- **Složky a pořadí:** připojení si roztřídíš do složek, až do osmi úrovní. Složka i připojení můžou mít vlastní ikonu a barvu. Pořadí změníš tažením za úchyt na začátku řádku, nebo z místní nabídky.
- **Jedno okno na Macu:** vlevo je hustý strom složek a připojení, vpravo záložky. Strom schováš tlačítkem v liště nebo ⌃⌘S a jeho šířku změníš tažením za hranu. Jeden klik připojení vybere, nebo přepne na jeho otevřenou záložku, dvojklik a Enter ho připojí. První záložka je Přehled: tabulka toho, co je ve vybrané složce.
- **Záložky na Macu:** pořadí změníš tažením, přepínáš ⌃⇥ a ⌃⇧⇥, zavíráš ⌘W. Skrytá záložka zůstane připojená, a když na tebe čeká s otázkou, upozorní na to. Tlačítkem v liště ji přesuneš do vlastního okna a zpátky, spojení se tím nepřeruší. Zavření hlavního okna odpojí, co je v záložkách, a napřed se zeptá. Přes celou obrazovku je vidět jen relace.
- **Oblíbené:** hvězdou označená připojení jsou nahoře a tlačítkem v liště si zobrazíš jen je.
- **Přístupové údaje:** účet s heslem nebo SSH klíčem uložíš jednou a použiješ ho u víc připojení, nebo ho z nabídky složky nastavíš všem v ní. Z těch, které už máš uložené u připojení, je aplikace udělá sama volbou Převzít z připojení.
- **SSH tunely:** server, přes který se jde k Macu, si uložíš zvlášť a v připojení ho jen vybereš. Zatím jen v aplikaci pro Apple.
- **Soubory přes SSH:** okno Soubory prochází server, nahrává, stahuje, přejmenovává a maže, na Macu i přetažením. Přenáší jednotlivé soubory, ne celé složky.
- **Soubory a zakrytí u Macu:** v nabídce relace pošleš soubory i složky na Mac, stáhneš je podle cesty a zakryješ jeho obrazovku, aby nikdo neviděl, co děláš. Zakrytí potřebuje na Macu zapnutou Vzdálenou správu a po odpojení se samo zruší. Je tam i zkušební Menší obraz pro pomalou síť.
- **Sdílená složka s Windows:** v úpravě připojení zapneš Sdílet složku a Windows ji ukážou jako disk RemoteApps. Platí jen v tomhle zařízení, a když připojení dostane jinou adresu z jiného zařízení nebo importem, musíš ji zapnout znovu.
- **Pokračování v tmux:** terminál SSH se po výpadku vrátí tam, kde skončil, když je na serveru `tmux`.
- **Import z `~/.ssh/config`:** na Macu přidá vybrané servery. Ty, které jdou přes ProxyJump nebo ProxyCommand, vynechá a řekne to.
- **Export a import:** všechna připojení, složky, přístupové údaje, tunely, hesla a SSH klíče přeneseš v jednom souboru `.remoteapps` zašifrovaném heslem. Otevře ho aplikace pro Apple i pro Windows, [formát](docs/FORMAT.md) je společný.
- **Synchronizace přes iCloud:** iPhone, iPad a Mac si drží stejná připojení, složky, přístupové údaje, tunely, hesla a importované SSH klíče. Potřebuje zapnutou Klíčenku na iCloudu, zapíná se v nabídce na každém zařízení zvlášť a Windows ji nemá.

V Nastavení (na Macu ⌘, a na iPhonu a iPadu v nabídce ⋯) je:

- **Zámek aplikace** přes Face ID, Touch ID nebo heslo k účtu, hned ji zamkneš ⌃⌘L. Připojení pod ním běží dál.
- **Obraz vzdálené plochy:** Běžný, Plynulejší, nebo Plynulejší s H.264. Kdyby se obraz kazil, vrať se k běžnému. Měření obrazu ukáže v rohu relace snímky a přijatá data za sekundu.
- **Víc oken** na iPadu: připojení otevřeš i ve vlastním okně. Zavřením okna skončí jen jeho připojení.
- **Otevírat připojení** na Macu: v záložce hlavního okna, nebo ve vlastním okně.
- **Ikona v liště nabídek** na Macu s oblíbenými připojeními. Aplikace s ní běží dál, i když zavřeš všechna okna.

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

Verze je čas sestavení ve tvaru `RRRRMMDD.HHMM`. Dosazují ji skripty, sestavení z Xcode má nulu.

### Aktualizace a vydání

Aplikace pro Mac hledá novou verzi na stránce vydání na GitHubu, nejvýš jednou denně, a nainstaluje ji až po potvrzení. Dá se to vypnout v nastavení (⌘,) a spustit ručně z nabídky **RemoteApps → Zkontrolovat aktualizace…** Před výměnou ověří podpis, tým, oprávnění i profil. Když nová verze nenaskočí, vrátí se původní.

Aplikace pro Windows to dělá stejně, jen podpis je vlastní: soubor `RemoteApps-Windows.exe.sig` vedle programu. Podrobnosti jsou v [jejím návodu](windows/README.md).

Nové vydání pro Mac i Windows sestaví, podepíše, ověří a po napsání „ano“ zveřejní tenhle skript. Program pro Windows předtím sestav skriptem `windows/build.sh`. S `--dry-run` nic nezveřejní a program pro Windows nepodepíše:

```bash
apple/publish.sh --dry-run
```

Klíč, kterým `windows/sign.sh` podepisuje program pro Windows, je jen v Klíčence Macu, na kterém se vydává (`cz.elvisek.remoteapps.windows-signing`). Zálohuj ho: bez něj nainstalované aplikace další verzi nepřijmou a každý si ji musí stáhnout ručně. V aplikaci Klíčenka u něj v Řízení přístupu zkontroluj, že mezi povolenými programy není `security` a macOS se na přístup ptá. Jinak ho bez ptaní přečte každý program, který u tebe běží.

Po změně závislostí obnov [licence použitých součástí](apple/THIRD_PARTY_LICENSES.md), na které odkazuje okno O aplikaci:

```bash
python3 apple/licenses.py
```

## Testy

Před testy, které volají `xcodebuild` přímo, po přidání souborů znovu spusť `cd apple && xcodegen generate`. `testing/mac/ui-test.sh` to dělá sám.

```bash
cd apple/Packages/RemoteKit && swift test
```

Testy RDP a SSH terminálu potřebují Docker, testy RDP i Rust. Servery si spustí samy:

```bash
testing/rdp/app-test.sh
```

```bash
testing/ssh/test.sh
```

Knihovnu RDP zkouší bez aplikace tenhle skript: pustí testy v Rustu a potom režimy obrazu, sdílenou složku a přesměrování na jiný server. Potřebuje Docker a Rust:

```bash
testing/rdp/core-test.sh
```

Ovládání na iPhonu a iPadu proti zkušebnímu Macu, v dočasných simulátorech:

```bash
testing/mac/ui-test.sh
```

Seznam, přetahování, editory, přístupové údaje, tunely, export, import a zapnutí synchronizace v běžícím simulátoru, server nepotřebují. Okno Soubory v nich místo serveru ukazuje smyšlené soubory (proměnná `REMOTEAPPS_FILES`) a ověření majitele zastupuje `REMOTEAPPS_OWNER`. Nechají po sobě několik připojení, tak je pouštěj jen v simulátoru, kde nic svého nemáš:

```bash
cd apple && xcodebuild test -project RemoteApps.xcodeproj -scheme iOSUITests -destination "platform=iOS Simulator,name=iPhone 18 Pro" -only-testing:RemoteAppsUITests/LibraryUITests ARCHS=arm64 CODE_SIGN_IDENTITY=-
```

Okna na Macu zkouší samo zkušební sestavení. Spočítá, kam spadnou přetažené položky, vyzkouší tažení a klávesy ve stromu, záložky, sbalení stromu, přesun relace a souborů mezi záložkou a vlastním oknem, otázky před zavřením a zámek, změří, že se editory vejdou bez posouvání, a uloží snímky oken. K ničemu se nepřipojuje a okna drží mimo obrazovku, jen vlastní okna relací na ní při vzniku krátce probliknou. Na konci musí napsat „Hotovo, všechno prošlo.“ Sestavení musí mít vlastní bundle id, aby nesáhlo na předvolby nainstalované aplikace:

```bash
WORK="$(mktemp -d)"; mkdir "$WORK/data" "$WORK/snimky"
(cd apple && xcodebuild build -project RemoteApps.xcodeproj -scheme RemoteApps -configuration Debug -destination "platform=macOS,arch=arm64" -derivedDataPath "$WORK/build" CODE_SIGNING_ALLOWED=NO PRODUCT_BUNDLE_IDENTIFIER=cz.elvisek.remoteapps.okna)
REMOTEAPPS_DATA="$WORK/data" REMOTEAPPS_SCREENS="$WORK/snimky" "$WORK/build/Build/Products/Debug/RemoteApps.app/Contents/MacOS/RemoteApps"
```

Aktualizaci aplikace pro Mac vyzkouší bez GitHubu `testing/mac/update-test.sh`, potřebuje k tomu tým pro podepisování.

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
- Sdílení obrazovky mělo ve starších verzích macOS kritickou chybu (CVE-2026-65400), na vzdáleném Macu měj aspoň macOS 26.6.1, 15.7.9 nebo 14.8.9.
- K Windows se připojí jen přes NLA. Certifikát, který neověří systém, musíš schválit a heslo odejde až potom. Změněný certifikát spojení zablokuje.
- Když server Windows předává připojení jinému počítači, aplikace za ním nejde, heslo ani sdílenou složku mu nepošle a řekne, kam připojení mělo jít. Přidej si ho jako samostatné připojení.
- Zámek aplikace je zámek obrazovky, ne šifrování: data nechrání před programy, které běží pod tvým účtem. Na iPhonu a iPadu se obsah aplikace navíc zakryje vždycky, když odejde z popředí, takže není vidět v přepínači aplikací.
- Hesla jsou jen v Klíčence, ve Windows ve Správci přihlašovacích údajů. Profily v `Application Support/RemoteApps` žádné heslo neobsahují.
- Hesla a importované SSH klíče opustí zařízení jen ve dvou případech, a o obou rozhoduješ ty: když zapneš synchronizaci, nebo když je vyexportuješ.
- Synchronizace posílá všechno (připojení, složky, přístupové údaje, tunely, hesla i importované klíče) přes Klíčenku na iCloudu, která obsah šifruje tak, že ho přečtou jen tvoje zařízení. Jestli je Klíčenka na iCloudu zapnutá, aplikace nepozná. Změny neohlašuje, takže je aplikace v popředí hledá každých 30 sekund.
- Hesla a klíče, které aplikace používá, jsou vždycky v Klíčence zařízení, se synchronizací i bez ní. Zapnutí je sloučí s iCloudem, vypnutí nic nemaže, ani tady, ani tam. U stejného připojení platí heslo uložené později, ale jinému serveru nebo účtu se nikdy nepošle.
- Heslo v přístupových údajích patří účtu, ne serveru. Pošle se všude, kde ty údaje vybereš, tedy jen tam, kam ho sám přiřadíš. Uložené heslo se neukazuje, jde jen změnit nebo odebrat. Když údaje smažeš, zůstane v připojeních jméno a na heslo se aplikace zeptá.
- Připojení s tunelem se nikdy nepřipojí přímo. Když vybraný tunel v zařízení není, aplikace to řekne a skončí.
- Co smažeš se zapnutou synchronizací, zmizí ze všech zařízení, která ji mají zapnutou. Co smažeš s vypnutou, to se po zapnutí z iCloudu vrátí. Když smažeš připojení a k němu jinde mezitím někdo uložil novější heslo, zmizí to heslo až po dni.
- Připojení a hesla, která přidáš importem, nepřebijí to, co už na iCloudu je; soubor může být starší. Smazané připojení import vrátí a stávající přepíše, jen když zvolíš Přepsat podle souboru.
- Když z Klíčenky na iCloudu zmizí všechno, co v ní aplikace měla, nejspíš se změnil účet. Synchronizace se zastaví a nic nenahraje ani nestáhne, dokud to nepotvrdíš nebo se původní obsah neobjeví.
- Export je vždy zašifrovaný heslem (AES-256-GCM, klíč z hesla přes PBKDF2 s 600 000 koly). Kdo má soubor i heslo, má přístup k tvým počítačům. Před exportem hesel a klíčů musíš na Apple zařízení potvrdit, že jsi to ty: Face ID, Touch ID nebo kódem. Zařízení bez kódu se nezeptá.
- Obsah importovaného souboru je nedůvěryhodný, i když heslo sedí. Heslo k jinému serveru nebo účtu se neuloží, k přístupovým údajům, které už máš, se soubor bez jejich hesla nepřipojí a klíče projdou stejnou kontrolou jako při ručním importu, včetně toho, že soukromá část patří k veřejné.
- Změněný klíč SSH serveru spojení zablokuje.
- U připojení SSH a Windows jde zapnout Neověřovat server. Aplikace pak přijme jakýkoli klíč nebo certifikát a nepozná, když se za server někdo vydává. Nic si přitom neukládá, takže po vypnutí platí dřív schválený klíč, i když se běžící relace sama obnovuje. Import volbu nikdy nezapne a pro Mac ani SSH tunely neplatí.
- SSH klíč zařízení vzniká v něm a jeho tajná část zůstává v jeho Klíčence. Nesynchronizuje se ani neexportuje, na server patří jen veřejný řádek. Stejně tak schválené klíče a certifikáty serverů: na novém zařízení je ověříš znovu.
- Ve Windows jsou SSH klíče v souborech zašifrovaných pro přihlášený účet Windows (DPAPI).
- Importovaný SSH klíč je na Apple zařízení v Klíčence. Klíč chráněný heslem zůstává zašifrovaný i v ní; heslo k němu se uloží, jen když to povolíš.
- SSH server musí umět podpisy a výměnu klíčů s SHA-2. K velmi starým serverům, které mají jen SHA-1 (zhruba OpenSSH před verzí 7.2, staré routery a NAS), se aplikace nepřipojí.
- Soubory se nahrávají i stahují pod dočasným názvem a přejmenují se, až když jsou celé. Když aplikace uprostřed nahrávání skončí, může na serveru zůstat skrytý soubor `.remoteapps-….tmp`. Na serveru, který neumí soubor nahradit najednou, může po výpadku zůstat i původní soubor pod názvem `.remoteapps-….tmp.puvodni`, dokud přenos nezopakuješ. Nedokončené nahrání na Mac přes Sdílení obrazovky tam může nechat neúplnou kopii. Stažené soubory se samy neotevírají a na Macu se označí jako z internetu.
- Ve sdílené složce vzdálené Windows uvidí a můžou měnit všechno, mimo ni se nedostanou. Složka je v předvolbách zařízení u adresy, pro kterou jsi ji zapnul. Import ani synchronizace ji nezapne, a když připojení změní adresu, přestane se sdílet.
- Výstup SSH serveru je nedůvěryhodný: smí vložit text do schránky, ale ne z ní číst, a otevřít se z něj dá jen odkaz na web.
- Aktualizace na Macu se bere jen ze stránky vydání projektu a nainstaluje se, jen když má stejný podpis jako běžící aplikace. Odesílá se při tom jen název a verze aplikace.
- Aktualizace ve Windows se bere odtamtud a nainstaluje se, jen když ji podepsal autor klíčem, jehož veřejná část je v aplikaci. Podepsaná je i verze a velikost, takže nejde podstrčit starší. První stažený soubor takhle ověřit nejde, program nemá certifikát, který by Windows znaly.
- Porty 5900 a 3389 nevystavuj do internetu. Používej místní síť, VPN nebo SSH tunel.

## Licence

Vlastní kód je pod licencí [MIT](LICENSE). Převzaté části mají svoje licence:

- `vendor` a `rdp/vendor`: licence je u každé složky.
- Soubory ve `windows` s řádkem `SPDX-License-Identifier: Apache-2.0` jsou přepsané z Marionette a platí pro ně [Apache-2.0](vendor/marionette/LICENSE-APACHE) a [NOTICE](vendor/marionette/NOTICE).
- Terminál xterm.js: [licence](windows/src/RemoteApps.Win/Terminal/web/LICENSES.txt).
- Všechno cizí, co je uvnitř programu, vypisuje THIRD_PARTY_LICENSES.md pro [Apple](apple/THIRD_PARTY_LICENSES.md) a pro [Windows](windows/THIRD_PARTY_LICENSES.md).
