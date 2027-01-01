# RemoteApps pro Windows

Umí tři druhy připojení a všechny běží přímo v okně aplikace:

- **Remote Desktop:** jiný počítač s Windows přes Vzdálenou plochu (RDP)
- **VNC / Apple Sharing:** Mac přes Sdílení obrazovky
- **Terminal / SSH:** příkazový řádek na serveru

SSH tunel zatím umí jen aplikace pro Mac, iPad a iPhone. Připojení s tunelem se tu ukáže, zachová a přenese, ale aplikace ho místo tunelu neotevře napřímo. Tunel jde v úpravě připojení vypnout.

Připojení jdou roztřídit do složek s vlastní ikonou a barvou, nejvýš do tří úrovní, a označit jako oblíbená. Pořadí se mění přetažením myší, z nabídky na pravém tlačítku, nebo klávesami Alt+↑ a Alt+↓. Ctrl+D připojení duplikuje.

Účet, který používá víc připojení, stačí uložit jednou v nabídce ⋯ › Přístupové údaje a u připojení ho vybrat. Jsou tam i SSH klíče. „Převzít z připojení…“ udělá společné údaje z hesel a klíčů, které už u připojení máš.

Všechno jde přenést mezi zařízeními jedním souborem `.remoteapps`, zašifrovaným heslem. V něm můžou být i hesla a SSH klíče. Formát dat i souboru je společný s aplikací pro Apple a popisuje ho [docs/FORMAT.md](../docs/FORMAT.md). Heslo k SSH tunelu se do Windows neimportuje, protože ho tahle aplikace nemá k čemu použít.

## Sestavení

Potřebuješ .NET SDK 11 a pro knihovnu RDP spuštěný Docker; funguje i na Macu. Výsledek je jeden soubor `windows/out/RemoteApps.exe` (Windows 10 a 11, x64).

```bash
windows/build.sh
```

SSH terminál zobrazuje WebView2, který Windows 11 i aktuální Windows 10 mají. Když chybí, aplikace to napíše i s adresou ke stažení. Nic jiného instalovat není potřeba.

Verze v okně „O aplikaci“ je čas sestavení. Po změně závislostí je nutné obnovit [licence třetích stran](THIRD_PARTY_LICENSES.md), na které okno odkazuje:

```bash
python3 windows/src/RemoteApps.Win/Licenses/generate.py
```

## Testy

Rychlé testy bez serverů:

```bash
dotnet test windows/RemoteApps.slnx
```

Jádro proti zkušebnímu Macu (potřebuje macOS s Xcode):

```bash
testing/mac/test.sh
```

SSH proti OpenSSH v Dockeru:

```bash
testing/ssh/test.sh windows
```

RDP proti FreeRDP v Dockeru a vlastnímu zkušebnímu serveru (jednou předtím `rdp/build-windows.sh`):

```bash
testing/rdp/app-test.sh windows
```

Stránka terminálu v Chromu bez okna (potřebuje Node a Google Chrome):

```bash
node testing/terminal/test.mjs
```

| Složka | Obsah |
|---|---|
| `src/Rfb.Core` | Protokol Sdílení obrazovky, přepis z Marionette (Apache-2.0) |
| `src/Rfb.Cli` | `rfb-cli`: snímek obrazovky, opakovaná přihlášení, měření rychlosti, fuzzing |
| `src/RemoteApps.Kit` | Připojení, složky, přístupové údaje, export a import, hesla, relace, klávesnice, schránka; bez závislosti na Windows |
| `src/RemoteApps.Ssh` | SSH spojení a klíče nad SSH.NET |
| `src/RemoteApps.Rdp` | RDP relace nad knihovnou `remote_rdp.dll` ze složky `rdp` |
| `src/RemoteApps.Win` | Okna (WPF), terminál (xterm.js) a volání Windows |

Výstupy sestavení jsou v `windows/artifacts.nosync`, protože složky s příponou `.nosync` iCloud vynechává.

Data jsou v `%LOCALAPPDATA%\RemoteApps`: připojení v `Profiles`, složky ve `Folders`, přístupové údaje v `Logins`, tunely v `Tunnels` a otisky serverů v `known-hosts.json`. Heslo v nich žádné není. SSH klíče jsou tamtéž v `Keys` zašifrované pro účet Windows (DPAPI). Hesla jsou ve Správci přihlašovacích údajů, u připojení pod `RemoteApps/screen-sharing/<id>` a u přístupových údajů pod `RemoteApps/login/<id>`.

Vzorové soubory `testing/export/sample.remoteapps` a `sample-2.remoteapps` a případy uspořádání složek v `testing/export/tree-cases.json` jsou společné s aplikací pro Apple.

### Okna ve Wine

Okna jde vyfotit i bez Windows, ve Wine v Dockeru (postup je v [testing/windows/Dockerfile](../testing/windows/Dockerfile)). Písma ikon tam chybí, takže se místo ikon ukazují čtverečky, a nově otevřené okno je někdy černé, dokud se nad ním nepohne myš. Skutečné Windows to nenahrazuje.

## Zkouška na skutečných Windows

Na skutečných Windows funguje připojení ke skutečnému Macu i SSH terminál včetně české diakritiky (31. 12. 2026). RDP je zatím vyzkoušené jen na Macu proti zkušebním serverům. Aplikace není podepsaná, takže Windows při prvním spuštění nejspíš varují.

**Hlavní okno, složky a přenos**

1. **Hlavní stránka:** bez připojení obrázek a tři stejně velká tlačítka, s připojeními pruh s obrázkem nad seznamem, který se v nízkém okně schová. Vyzkoušet i zmenšení okna a měřítko 150 %.
2. **Složky:** založit i podsložku, změnit ikonu, barvu a umístění, sbalit (Enter, mezerník, šipky vlevo a vpravo), smazat složku. Její obsah zůstane.
3. **Přetahování:** změnit pořadí připojení i složek, přetáhnout do složky, do Oblíbených a pod seznam. Čára nebo rámeček ukazuje, kam položka spadne, u kraje se seznam posouvá, Esc tažení zruší. Vyzkoušet i dotykem a při měřítku 150 %.
4. **Oblíbené:** přidat, zapnout a vypnout filtr hvězdou nahoře.
5. **Přístupové údaje:** převzít z připojení a připojit se bez zadávání hesla. Zadat špatné a pak správné heslo: okno řekne, do kterých údajů se uloží.
6. **Editor:** vejde se bez posouvání i při 1366×768 a měřítku 150 %.
7. **Ikony a barvy:** ve Windows 10 i 11 se místo žádné ikony neukáže čtvereček. Barvy se změní hned po přepnutí světlého a tmavého režimu.
8. **Export a import:** přenést připojení s hesly, přístupovými údaji a klíčem na druhé zařízení, i mezi Windows a Macem, a připojit se bez zadávání hesla. Souhrn a výsledek se překreslí hned. Po importu do prázdné aplikace fungují v seznamu hned šipky a Enter.
9. **Čtečka obrazovky:** přečte záhlaví složky i s úrovní a s tím, jestli je sbalená, a názvy ikon a barev.

**SSH terminál**

1. **První připojení:** ukáže otisk klíče serveru, po schválení se zeptá na heslo a objeví se terminál.
2. **Klávesy:** diakritika a zvláštní znaky fungují (31. 12. 2026). Zbývají šipky a F1 až F12 ve `vim` nebo `htop`.
3. **Kopírování:** Ctrl+C s výběrem kopíruje, bez výběru přeruší program. Ctrl+V a pravé tlačítko vloží, více řádků až po potvrzení.
4. **Okno:** změna velikosti, Alt+F4, Ctrl+Alt+Home na lištu a Esc zpět, Alt+Tab jinam a zpět, světlý a tmavý režim.
5. **Klíče:** přihlášení klíčem zařízení a importovaným klíčem ze souboru i ze schránky.
6. **Výpadek:** vypnout a zapnout Wi-Fi. Spojení se obnoví samo a na nic se neptá.

**Vzdálená plocha (RDP)**

1. **První připojení:** schválení certifikátu, pak přihlášení účtem `POČÍTAČ\uživatel` i e-mailem účtu Microsoft.
2. **Obraz:** ostrý při měřítku 100, 150 a 200 %, správně i po změně velikosti okna, na celé obrazovce a po přesunu na jiný monitor.
3. **Klávesy:** české QWERTZ i QWERTY, Caps Lock a Num Lock, nabídka zkratek (Ctrl+Alt+Del a další).
4. **Schránka:** text oběma směry včetně diakritiky.

**Mac** (okno relace se kvůli RDP přepracovalo)

1. **Čeština:** ě š č ř ž ý á í é, háček a čárka s velkým i malým písmenem, AltGr, Caps Lock, numerická klávesnice.
2. **Klávesy pro Mac:** Ctrl+C a Ctrl+V, Alt+Tab, Ctrl+Tab. Po přepnutí do jiného programu tam musí Ctrl, Alt, Shift i klávesa Windows fungovat normálně, i po Win+L.
3. **Cesta ven z obrazu:** Ctrl+Alt+Home přejde na lištu, Ctrl+Alt+Enter přepne celou obrazovku.
4. **Skutečný Mac:** přihlášení, špatné a pak správné heslo, plynulost, dva displeje, kurzor.
5. **Schránka:** text oběma směry včetně diakritiky a emoji. Heslo ze správce hesel se přenést nemá.
6. **Výpadek:** vypnout a zapnout Wi-Fi, uspat a probudit počítač. Připojení se má obnovit bez ptaní na heslo.
