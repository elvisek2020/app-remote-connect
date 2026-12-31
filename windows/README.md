# RemoteApps pro Windows

Připojí se k Macu přes Sdílení obrazovky, k jinému počítači s Windows přes Vzdálenou plochu (RDP) a k serverům přes SSH terminál. Všechno běží přímo v okně aplikace. SSH tunel k Macu zatím umí jen aplikace pro Mac, iPad a iPhone.

## Sestavení

Potřebuješ .NET SDK 11 a pro knihovnu RDP spuštěný Docker; funguje i na Macu. Výsledek je jeden soubor `windows/out/RemoteApps.exe` (Windows 10 a 11, x64).

```bash
windows/build.sh
```

SSH terminál zobrazuje WebView2, který Windows 11 i aktuální Windows 10 mají. Když chybí, aplikace to napíše i s adresou ke stažení. Nic jiného instalovat není potřeba.

Po změně závislostí je nutné obnovit přehled licencí, který ukazuje „O aplikaci“:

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
| `src/RemoteApps.Kit` | Profily, hesla, relace, klávesnice, schránka; bez závislosti na Windows |
| `src/RemoteApps.Ssh` | SSH spojení a klíče nad SSH.NET |
| `src/RemoteApps.Rdp` | RDP relace nad knihovnou `remote_rdp.dll` ze složky `rdp` |
| `src/RemoteApps.Win` | Okna (WPF), terminál (xterm.js) a volání Windows |

Výstupy sestavení jsou v `windows/artifacts.nosync`, protože složky s příponou `.nosync` iCloud vynechává.

Profily a otisky serverů jsou v `%LOCALAPPDATA%\RemoteApps`, SSH klíče tamtéž v `Keys` zašifrované pro účet Windows (DPAPI), hesla ve Správci přihlašovacích údajů.

## Zkouška na skutečných Windows

Připojení ke skutečnému Macu na skutečných Windows funguje (31. 12. 2026, verze 0.1.0). SSH a RDP jsou vyzkoušené jen na Macu proti zkušebním serverům, okna jen ve Wine. Aplikace není podepsaná, takže Windows při prvním spuštění nejspíš varují.

**SSH terminál**

1. **První připojení:** ukáže otisk klíče serveru, po schválení se zeptá na heslo a objeví se terminál.
2. **Klávesy:** ě š č ř ž, háček a čárka s písmenem, AltGr (@ # & { } |), šipky a F1 až F12 ve `vim` nebo `htop`.
3. **Kopírování:** Ctrl+C s výběrem kopíruje, bez výběru přeruší program. Ctrl+V a pravé tlačítko vloží, více řádků až po potvrzení.
4. **Okno:** změna velikosti, Alt+F4, Ctrl+Alt+Home na lištu a Esc zpět, Alt+Tab jinam a zpět, světlý a tmavý režim.
5. **Klíče:** přihlášení klíčem počítače a importovaným klíčem ze souboru i ze schránky.
6. **Výpadek:** vypnout a zapnout Wi-Fi. Spojení se obnoví samo a na nic se neptá.

**Vzdálená plocha (RDP)**

1. **První připojení:** schválení certifikátu, pak přihlášení účtem `POČÍTAČ\uživatel` i e-mailem účtu Microsoft.
2. **Obraz:** ostrý při měřítku 100, 150 a 200 %, správně i po změně velikosti okna, na celé obrazovce a po přesunu na jiný monitor.
3. **Klávesy:** české QWERTZ i QWERTY, Caps Lock a Num Lock, nabídka zkratek (Ctrl+Alt+Del a další).
4. **Schránka:** text oběma směry včetně diakritiky.

**Mac** (okno relace se kvůli RDP přepracovalo)

1. **Ukázka bez sítě:** `RemoteApps.exe -demo`. Míč se pohybuje plynule a ikony v tlačítkách nejsou prázdné čtverečky.
2. **Čeština:** ě š č ř ž ý á í é, háček a čárka s velkým i malým písmenem, AltGr, Caps Lock, numerická klávesnice.
3. **Klávesy pro Mac:** Ctrl+C a Ctrl+V, Alt+Tab, Ctrl+Tab. Po přepnutí do jiného programu tam musí Ctrl, Alt, Shift i klávesa Windows fungovat normálně, i po Win+L.
4. **Cesta ven z obrazu:** Ctrl+Alt+Home přejde na lištu, Ctrl+Alt+Enter přepne celou obrazovku.
5. **Skutečný Mac:** přihlášení, špatné a pak správné heslo, plynulost, dva displeje, kurzor.
6. **Schránka:** text oběma směry včetně diakritiky a emoji. Heslo ze správce hesel se přenést nemá.
7. **Výpadek:** vypnout a zapnout Wi-Fi, uspat a probudit počítač. Připojení se má obnovit bez ptaní na heslo.
