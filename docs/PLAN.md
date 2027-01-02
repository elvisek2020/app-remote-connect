# Plán: klient pro vzdálený přístup na iPadu, iPhonu, Macu a Windows

Stav k 1. 1. 2027. Vychází z PRD v této složce, rozšiřuje ho o iPhone a macOS a opravuje body, které se při ověřování ukázaly jako neplatné. Etapy níže nahrazují etapy E1–E6 z PRD.

**Další vývoj řídí [PLAN-2027.md](PLAN-2027.md).** Tady zůstává architektura, její důvody a co je hotové a vyzkoušené. Otevřené etapy 7 a 9 a balíček MSIX nahrazuje nový plán, otevřené zkoušky platí dál jako jeho blok B.

## 1. Shrnutí

- **Dvě aplikace místo čtyř.** Jedna společná aplikace ve Swiftu pro iPhone, iPad a Mac a jedna aplikace ve WPF (C#) pro Windows.
- **Společné jádro v Rustu z PRD nedoporučuji.** Dávalo smysl pro dvojici iPad a Windows. Teď jsou tři ze čtyř platforem od Applu a existuje pro ně hotový základ ve Swiftu s licencí Apache-2.0: balíčky projektu Marionette.
- **Všechno běží přímo v naší aplikaci.** VNC, RDP i SSH mají vlastní vestavěný klient. Nic se neotevírá v jiné nainstalované aplikaci (rozhodnutí z 30. 12. 2026).
- **Pořadí:** VNC k Macu → RDP na Apple zařízeních → SSH terminál → Windows → VNC pro Linux a Raspberry Pi.
- **Hotové nástroje nevyhovují,** proto stavíme vlastní aplikaci bez ohledu na ně.

## 2. Architektura

```mermaid
flowchart TB
  subgraph Apple["Apple aplikace: iPhone, iPad, Mac"]
    UI1["SwiftUI: knihovna, nastavení, relace"]
    IN["Vstup: UIView pro iPhone a iPad, NSView pro Mac"]
    RK["RemoteKit: profily, stav relace, Keychain"]
    MAR["Balíčky Marionette, Apache-2.0"]
    TERM["SwiftTerm"]
    RDP1["RDP: IronRDP"]
    UI1 --> RK
    IN --> RK
    RK --> MAR
    RK --> TERM
    RK --> RDP1
  end
  subgraph Win["Windows aplikace"]
    UI2["WPF: strom, přehled a připojení v záložkách"]
    CORE["Rfb.Core v C#"]
    SSH["SSH.NET a xterm.js"]
    RDP2["RDP: IronRDP, stejná knihovna"]
    UI2 --> CORE
    UI2 --> SSH
    UI2 --> RDP2
  end
  SH["Společné: formát profilů a testovací vektory"]
  SH -.-> RK
  SH -.-> CORE
```

| Část | Technologie | Co dělá |
|---|---|---|
| Apple aplikace | Jeden multiplatformní SwiftUI projekt, nativní macOS (ne Catalyst), xcodegen | Společná knihovna, nastavení a relace; zvlášť jen vstup, okna a nabídky |
| Apple protokol | 9 balíčků Marionette připnutých na v1.0.2 (`97a08a7`) | Přihlášení typem 36, šifrovaná relace, obraz, schránka, výběr displeje, vykreslování přes Metal, SSH tunel |
| Terminál na Apple | SwiftTerm, přesně 1.99.6 | SSH terminál |
| RDP na Apple | IronRDP v Rustu, připojený jako knihovna; záloha FreeRDP | Relace Windows přímo v okně aplikace |
| Windows jádro | C#, `net10.0`, bez závislosti na Windows | Přepis přihlášení a obrazu z Marionette; testuje se už na Macu |
| Windows logika | C#, `net10.0`, knihovna `RemoteApps.Kit` | Profily, relace, převod kláves, schránka; testuje se už na Macu |
| Windows aplikace | WPF, `net10.0-windows`, vykreslování přes `WriteableBitmap`; Direct3D 11 jen když by to nestačilo | Okna, klávesnice, Credential Manager |
| Terminál na Windows | SSH.NET 2026.0.1 a xterm.js 6 ve WebView2 | SSH terminál; tunel pro VNC zatím chybí |
| RDP na Windows | Stejná knihovna `rdp/core` jako na Apple, přeložená do `remote_rdp.dll` | Relace Windows přímo v okně aplikace |
| Společné testy | Vzorky a vektory vytvořené Swiftem, zkušební Mac `testing/mac` | Obě jádra musí projít stejnými testy |

### Proč ne jiná varianta

| Varianta | Výhoda | Proč ne |
|---|---|---|
| Jádro v Rustu a nativní UI (doporučení PRD) | Protokol Applu se opravuje jen na jednom místě | Nenašli jsme projekt v Rustu, který by spojoval přihlášení typem 36 s šifrovanou relací Applu. Museli bychom to napsat, než by cokoli fungovalo. Přibyly by i dvě vrstvy propojení jazyků. |
| Jedno UI pro vše (Flutter nebo Tauri s Rustem) | Nejméně kódu pro UI | Výkon obrazu není ověřený a chybí stejná část protokolu jako výše |
| Fork celé aplikace Marionette | Nejrychlejší cesta na iPad a iPhone | Apple aplikace by musela být pod GPL a distribuce přes App Store by byla riziková |

**Cena zvolené cesty:** protokol Applu udržujeme dvakrát, ve Swiftu a v C#. Windows bude mít méně funkcí (bez režimu High Performance a zvuku). Marionette je projekt starý měsíc a téměř celý od jednoho autora, takže musíme počítat s tím, že si převzatý kód budeme udržovat sami.

## 3. Co se mění proti PRD

| PRD | Zjištění | Dopad |
|---|---|---|
| Marionette umí typy 30, 33 a 36 | V kódu jsou typy 36, 30 a 2; typ 33 chybí | Typ 33 je volitelný, základem je 36 |
| Marionette je pro iPad | Podporuje i iPhone; balíčky deklarují i macOS, aplikace pro Mac neexistuje | Mac potřebuje vlastní vstup a okna |
| Škálování na straně Macu až po MVP | Bez něj bude 5K obraz pravděpodobně pomalý | Přesun do první verze; v balíčcích je zpráva připravená, ale neposílá se |
| 30 fps při 5K | Žádný zdroj to neměří | Cíl 30 fps platí jen pro High Performance do 3840 × 2160; jinak měříme a zapisujeme |
| Zamčení ukazatele na iPadu v MVP | VNC posílá absolutní pozice, zámek není potřeba | Vypadává z MVP |
| Povolení místní sítě jen na iPadu | Platí i pro iPhone a macOS 15+ | Aplikace musí umět stav „čekám na povolení“ |
| WPF na .NET 8+ | .NET 8 a 9 nejsou od 10. 11. 2026 podporované | `net10.0-windows` |
| IronRDP na iPadu včetně H.264 | Na Apple platformách nemá vestavěný hardwarový dekodér | První verze RDP bez H.264, vlastní dekodér přes VideoToolbox až potom |
| Kódování 1001 | Balíčky ho neumí a není potřeba | Vypadává; 1011 je naopak hned v první verzi |

### Nové požadavky

| ID | Platforma | Požadavek |
|---|---|---|
| R-SEC-03 | Vše | K Macu se připojit jen typem 36 a jen šifrovaně. Marionette má `requiresSRP` i `requiresEncryption` ve výchozím stavu vypnuté, takže by přijala i slabý typ 30. Obě volby zapneme a pohlídáme testem. |
| R-SEC-04 | Vše | Nejnižší bezpečné verze macOS kvůli CVE-2026-65400 uvést v README (v úpravě připojení zrušeno na přání uživatele 1. 1. 2027) |
| R-IN-03 | Mac | Cmd+Tab a Cmd+Space tlačítkem nebo přemapováním, bez zvláštního oprávnění. Přímé zachytávání jen jako volba: macOS 27.3 u něj zobrazuje důrazné varování. |
| R-IN-04 | iPhone | Režim trackpadu, přiblížení sledující kurzor, lišta s Cmd, Option, Ctrl, Shift, Esc, šipkami a F1–F12 |
| R-UI-01 | iPhone | Klávesnice nemění vzdálené rozlišení; nic není pod Dynamic Island |
| R-NET-02 | iPhone, iPad, Mac | Vysvětlit chybějící povolení místní sítě a zotavit se bez restartu |
| R-RDP-03 | Vše | RDP běží uvnitř aplikace, neotevírá se jiný klient |
| R-RDP-04 | Vše | Certifikát serveru se ověřuje a připíná; změněný certifikát spojení zablokuje. IronRDP má ověřování ve výchozím stavu vypnuté. |
| R-DATA-01 | Vše | Jeden soubor na profil, verzovaný formát, uvnitř jen odkaz na tajemství |

## 4. Etapy

Každá etapa končí něčím, co jde spustit. Velikost je relativní.

### Etapa 0: základ (hotovo až na měření přihlášení a zkoušku iPhonu)

- [x] Git repozitář, převzatých 9 balíčků, sestavení jedním skriptem
- [x] Testy balíčků na tomto Macu. Jediný neprojde kvůli síti: čeká na adresu, která mlčí, ale místní síť ji hned odmítne.
- [x] Jádro `RemoteKit`: profily, Klíčenka, klíče SSH serverů, relace, obnovení spojení, schránka
- [x] Aplikace se spustí na Macu a v simulátorech iPhonu a iPadu, ovládání ověřené na zkušebním Macu (`testing/mac/ui-test.sh`)
- [ ] Přihlášení ke skutečnému Macu 20× z 20, medián do 2 s
- [ ] Špatné heslo skončí chybou do 3 s a v logu Macu není pokus o typ 30
- [x] Skutečný iPad: ovládání Macu, schránka, obnovení spojení, Vysoký výkon a SSH, viz [ZKOUSKA-IPAD.md](ZKOUSKA-IPAD.md) (potvrzeno 31. 12. 2026)
- [x] Skutečný iPhone: ovládání Macu a SSH (potvrzeno 31. 12. 2026)
- [ ] Chování Macu, který spí, nemá monitor nebo po restartu čeká na FileVault

### Etapa 1: Mac (L)

**1a, první použitelná verze:** připojení, obraz, škálování do okna, klávesnice a myš, heslo v Keychainu.

**1b, denní používání:** škálování na straně Macu, výběr displeje, textová schránka, SSH tunel, automatické obnovení spojení.

**Hotovo, když:**
- plocha 5120 × 2880 se vejde do okna 1920 × 1080 bez posuvníků a změna velikosti se překreslí do 100 ms;
- medián od stisku klávesy po změnu obrazu je do 100 ms na LAN;
- poloviční škálování sníží objem dat při plném překreslení aspoň o 60 % a kliknutí sedí na 2 pixely;
- VNC přes SSH tunel projde 100× ze 100 a změněný klíč serveru spojení zablokuje;
- heslo není v profilech ani v logu;
- proběhla bezpečnostní kontrola přihlášení, šifrování a parserů. **Do té doby aplikaci nepoužívat s hlavním účtem macOS.**

### Etapa 2: iPad (M)

Stejný základ, nový vstup: hardwarová klávesnice, trackpad, dotyk, více oken a High Performance.

**Hotovo, když:**
- Option+Tab dorazí na Mac jako Cmd+Tab a fungují všechny kombinace, které si nenechává iPadOS;
- po 5 minutách na pozadí je obraz zpět do 3 s od odemčení přes Face ID, v 9 z 10 pokusů;
- High Performance běží aspoň 30 fps do 3840 × 2160 a displeje Macu se po relaci vždy vrátí, 10× z 10;
- profil z Macu se na iPadu otevře a neobsahuje žádné tajemství.

### Etapa 3: iPhone (M)

Vlastní ovládání, ne zmenšený iPad.

**Hotovo, když:**
- jednou rukou a bez klávesnice jde otevřít Safari, napsat adresu, zkopírovat text a zavřít okno přes Cmd+W;
- tlačítko pro zavření okna jde v režimu trackpadu trefit 19× z 20;
- aplikace vydrží 30 minut připojená k 5K Macu; cíl je paměť pod 500 MB.

### Etapa R: RDP přímo v Apple aplikaci (funguje i se skutečnými Windows)

- [x] Přihlášení nástrojem `rdp-spike` ke skutečným Windows
- [x] Knihovna `rdp/core` nad IronRDP pro Mac, iPhone a iPad, relace v balíčku `RdpBackend`
- [x] Profily Windows, certifikát schválený uživatelem, převod kláves a myši včetně českých mrtvých kláves
- [x] Celý průchod proti serveru FreeRDP na Macu a v simulátorech iPhonu a iPadu
- [x] Skutečné Windows z aplikace (potvrzeno 1. 1. 2027)
- [ ] Plynulost obrazu v nových režimech a sdílená složka proti skutečným Windows
- [ ] Skutečný iPhone a iPad
- [ ] Rozhodnout podle zkoušky, jestli je potřeba hardwarové H.264 (dekodér přes VideoToolbox)

**Záloha:** když by výkon nestačil ani s H.264, použijeme FreeRDP. Kerberos by se musel sestavovat zvlášť a kvůli častým bezpečnostním opravám se musí pravidelně aktualizovat.

### Etapa 4: jádro pro Windows a první obraz (hotovo až na skutečné PC)

Jádro `windows/src/Rfb.Core` je přepis z Marionette. Umí jen přihlášení typem 36 a šifrovanou relaci ve standardním režimu.

- [x] Stejné testovací vektory jako ve Swiftu; dekodér dává ve 401 případech shodné pixely i chyby
- [x] Celé relace proti zkušebnímu Macu ve Swiftu (`testing/mac/test.sh`), včetně falešného Macu, chybějícího šifrování a výpadků
- [x] 100 přihlášení po sobě, nejdelší 0,2 s (zkušební Mac počítá jen 1 000 kol PBKDF2, skutečný asi 156 000)
- [x] Nezávislá kontrola kódu, všech 13 nálezů opraveno
- [ ] Hodina fuzzingu (zatím 90 s bez problému, `rfb-cli fuzz`)
- [x] Živá plocha skutečného Macu na skutečných Windows (potvrzeno 31. 12. 2026)
- [ ] Rychlost na x64 PC: umělé 5K snímky aspoň 30 fps (`rfb-cli bench`; na Macu s M4 25 až 244 fps podle obsahu)

**Záloha:** pokud bude dekodér v C# pomalý, použijeme jen pro něj malou knihovnu v Rustu z projektu zdesk (MIT).

### Etapa 5: aplikace pro Windows (Mac a SSH fungují, RDP čeká na zkoušku)

- [x] Knihovna připojení, úprava, přihlášení, relace s obrazem, klávesnicí, myší a schránkou
- [x] `windows/build.sh` sestaví na Macu jeden soubor `RemoteApps.exe`
- [x] Průchod ve Wine: přihlášení ke zkušebnímu Macu, obraz, Ctrl+C jako ⌘C, Alt+Tab jako ⌘Tab, schránka, uložené heslo
- [x] Skutečné Windows proti skutečnému Macu (potvrzeno 31. 12. 2026)
- [ ] Projít zvlášť české klávesy, schránku, dva displeje a výpadek podle `windows/README.md`
- [x] Logo a ikona
- [ ] SSH tunel k Macu, instalační balíček MSIX a podpis

**Hotovo, když:**
- platí cíle pro obraz a odezvu z etapy 1, měřené na skutečném PC, ne ve virtuálu;
- Ctrl+C a Ctrl+V fungují jako Cmd+C a Cmd+V; Alt+Tab jde na Mac, jen když má relace fokus;
- po 50 přepnutích fokusu nezůstane žádná klávesa viset;
- heslo je jen v Credential Manageru;
- instalační balíček MSIX jde nainstalovat, aktualizovat a odebrat.

### Etapa 6: SSH terminál (na Apple zařízeních hotovo, zkouší se v provozu)

- [x] Interaktivní terminál v balíčku SwiftSSH2, zobrazení přes SwiftTerm na Macu, iPhonu a iPadu
- [x] Přihlášení heslem i klíčem ed25519, který vznikne v zařízení; změněný klíč serveru spojení zablokuje
- [x] `vim` a `htop` se proti OpenSSH vykreslují správně i po změně velikosti
- [x] Obnovení po výpadku a servery, které se nechovají jako OpenSSH (`testing/ssh/rude.py`)
- [x] Nezávislá kontrola kódu, všech 9 nálezů opraveno
- [x] Skutečný server (potvrzeno 30. 12. 2026)
- [ ] Projít zvlášť Raspberry Pi a Synology, klíčem i heslem
- [x] Skutečný iPad, `tmux` (potvrzeno 31. 12. 2026)
- [x] Skutečný iPhone (potvrzeno 31. 12. 2026)
- [x] Import vlastních klíčů Ed25519, RSA a ECDSA (OpenSSH, PEM, PKCS#8, i chráněné heslem), ze souboru nebo schránky; nezávislá kontrola, všechny nálezy opravené
- [x] Klíče i pro SSH tunel k Macu
- [ ] Podle potřeby: bezpečnostní klíče (YubiKey), soubory PuTTY
- [x] Aplikace pro Windows: terminál i import klíčů, 143 testů proti OpenSSH v Dockeru, stránka terminálu vyzkoušená v Chromu
- [x] Terminál na skutečných Windows včetně české diakritiky (potvrzeno 31. 12. 2026)

### Etapa 7: VNC pro Linux a Raspberry Pi (nahrazeno blokem E v [PLAN-2027.md](PLAN-2027.md))

**Hotovo, když:** TigerVNC a wayvnc fungují ze všech aplikací s heslem VNC i s VeNCrypt, a nešifrované spojení je jasně označené a nabídne SSH tunel. PRD mělo tuto část v MVP; pokud ji potřebuješ dřív, jde přesunout za etapu 1.

### Etapa 8: RDP přímo v aplikaci pro Windows (zapojeno, čeká na skutečné Windows)

Místo ovladače Microsoftu používáme stejnou knihovnu jako na Apple zařízeních. Certifikát se tak schvaluje a připíná všude stejně a opravuje se jen jeden kód. **Firemní počítače až po písemném souhlasu firemní bezpečnosti.**

- [x] `remote_rdp.dll` bez dalších závislostí, sestavení v Dockeru (`rdp/build-windows.sh`)
- [x] 43 testů proti FreeRDP a vlastnímu serveru: přihlášení, certifikát, obraz, změna velikosti, klávesy, schránka
- [x] Přihlášení a obraz ve Wine
- [x] Nezávislá kontrola SSH, RDP a oken, všech 9 potvrzených nálezů opraveno
- [ ] Skutečné Windows proti skutečným Windows podle `windows/README.md`

### Etapa S: knihovna, přenos a synchronizace (hotovo až na přenos se skutečnými Windows)

- [x] Složky s názvem, ikonou a barvou ve všech aplikacích
- [x] Export a import připojení včetně hesel a SSH klíčů, stejný soubor pro Apple i Windows ([FORMAT.md](FORMAT.md), vzorek v `testing/export`)
- [x] Přenos ověřený v obou směrech i zpět: 22 knihoven, 600 dvojic náhodných importů a 821 poškozených nebo podvržených souborů
- [x] Synchronizace iPhonu, iPadu a Macu přes Klíčenku na iCloudu, zapíná se na každém zařízení zvlášť
- [x] Úvodní obrázek, stejně velká tlačítka na hlavní stránce i na kartě po konci relace, nižší lišta nad klávesnicí na iPhonu
- [x] Synchronizace mezi skutečným iPhonem a iPadem, stažení připojení a složky do skutečného Macu (31. 12. 2026)
- [x] Složky do tří úrovní, pořadí přetažením, duplikování, Oblíbené s filtrem, kratší editory a jednotné názvy druhů připojení
- [x] Přístupové údaje a SSH tunely spravované zvlášť, v připojení se jen vyberou; starší tunely se převedou samy
- [x] Složky do osmi úrovní; zařízení se starší verzí je můžou zploštit, proto nejdřív aktualizovat všechna ([FORMAT.md](FORMAT.md))
- [x] Nové okno pro Mac a Windows: strom vlevo, přehled složky a připojení v záložkách, které jde přesunout do vlastního okna a zpátky
- [ ] Nové okno se skutečnými servery na Macu a na skutečných Windows podle [windows/README.md](../windows/README.md), hlavně přesun běžícího terminálu a zkratky v něm
- [x] Nezávislá kontrola přístupových údajů, tunelů a tehdejšího seznamu: 32 nálezů; 31 opravených, na převzetí údajů vedle starší verze aplikace upozorňuje
- [ ] Nový seznam, přístupové údaje a tunely na skutečných zařízeních podle [ZKOUSKA-IPAD.md](ZKOUSKA-IPAD.md)
- [ ] SSH tunel v aplikaci pro Windows; zatím ho jen uchová a připojení přes něj odmítne
- [ ] Zbylé body synchronizace podle [ZKOUSKA-IPAD.md](ZKOUSKA-IPAD.md)
- [ ] Přenos mezi skutečnými Windows a iPhonem

**Proč Klíčenka, a ne úložiště iCloudu:** osobnímu týmu zdarma Apple oprávnění pro iCloud nepovolí. Položky v Klíčence na iCloudu ho nepotřebují a jsou šifrované mezi zařízeními. Klíč zařízení, schválené klíče serverů a certifikáty se nepřenášejí nikdy.

### Etapa V: verze a aktualizace na Macu (hotovo)

- [x] Verze je čas sestavení, okno O aplikaci je na všech zařízeních stejné
- [x] Aplikace pro Mac hledá novou verzi na GitHubu a před výměnou ověří podpis, tým, oprávnění a profil; když se nová nespustí, vrátí původní (`testing/mac/update-test.sh`)
- [x] První veřejné vydání `v20270101.0919` (`apple/publish.sh`). Zveřejňuje jméno z certifikátu, číslo týmu a identifikátory registrovaných Maců a běží jen na nich; cesty do domovské složky v něm nejsou.

### Etapa 9: volitelné doplňky (nahrazeno [PLAN-2027.md](PLAN-2027.md))

Jen to, co bude po několika týdnech používání skutečně chybět: zachytávání systémových zkratek na Macu, typ 33, SSH agent, zvuk, přenos souborů.

## 5. Struktura repozitáře

```
apple/            project.yml, App/{Shared,iOS,macOS}, Packages/
rdp/              knihovna RDP v Rustu (core), zkušební nástroj (spike)
vendor/marionette/  9 balíčků, NOTICE, licence, vlastní úpravy v patches/
windows/          Rfb.Core (Mac), RemoteApps.Ssh, RemoteApps.Rdp, RemoteApps.Kit (logika), RemoteApps.Win (okna), Rfb.Cli (zkoušky), tests
testing/          zkušební Mac, SSH a RDP servery, Wine pro okna Windows
docs/             PRD, tento plán
```

Kontrola v CI: sestavení selže, pokud se do aplikace dostane kód pod GPL. Nesmí se převzít `App/`, `SwiftVNCClient` ani `MarionetteKit` jako celek.

## 6. Prostředí a náklady

| Položka | Stav a doporučení |
|---|---|
| Xcode 27.3, .NET 11, xcodegen | Nainstalováno. Stačí i pro `net10.0` a WPF: testy běží na runtime 11 (`RollForward`) a `.exe` v sobě nese vlastní .NET 10. |
| Rust | Nainstalovaný 1.101 v `~/.cargo` a `~/.rustup`, profil shellu beze změny |
| Apple účet | Osobní tým zdarma, bez oprávnění pro iCloud. Profily platí do 31. 12. 2027, certifikát jen do 9. 10. 2027; pak stačí aplikaci znovu nahrát (`apple/install.sh`). Apple pro tým zdarma uvádí 7 dní, ověří to zkouška B3 v [PLAN-2027.md](PLAN-2027.md). |
| Podpis pro Windows | Vlastní certifikát a MSIX; instalace vyžaduje práva správce. Azure Artifact Signing není pro jednotlivce z ČR dostupný. |
| Windows pro testy | Virtuál VMware Fusion 26H2 na běžné zkoušení, skutečné x64 PC na měření výkonu |
| Mac pro testy | Virtuál s macOS 27.3 (zhruba 36 GB) a skutečný Mac pro 5K a více monitorů. Se 16 GB RAM spouštět jen jeden virtuál najednou. |

## 7. Rizika

| Riziko | Opatření |
|---|---|
| Apple změní nedokumentovaný protokol | Test přihlášení obou jader po každé aktualizaci macOS |
| Marionette přestane být udržovaná | Připnutá verze, málo vlastních úprav, porozumět převzatému kódu |
| Převzatý kód pracuje s heslem k Macu a o nezávislé kontrole nevíme | Vlastní kontrola a fuzzing v etapě 1, provoz jen na LAN nebo VPN |
| 5K obraz bude v běžném režimu pomalý | Škálování na straně Macu, High Performance na Apple zařízeních |
| Swift a C# se rozejdou | Společné vektory a porovnání pixelů |

### Kdy přestat nebo změnit směr

- Balíčky nejdou sestavit nebo typ 36 na potřebném Macu nefunguje: návrat k jádru v Rustu.
- Hotovou aplikaci dva týdny po dokončení etapy nepoužíváš.

## 8. Rozhodnutí na tobě

| Otázka | Výchozí volba v plánu | Co změní jiná odpověď |
|---|---|---|
| Smí být kód pod GPL? | Ne | Fork Marionette zrychlí iPad a iPhone |
| Mají všechna Apple zařízení verzi 26+ a Macy, na kterých aplikace poběží, čip Apple? | Ano | Základ by se musel vybrat znovu |
| Jak důležitý je Windows? | Až po Apple platformách | Etapy 4 a 5 jdou přesunout hned za Mac |
| Máš vlastní x64 PC s právy správce? | Ano | Bez něj nejde etapy 4 a 5 převzít |

## 9. Co je ověřené a co ne

**Ověřeno ve zdrojovém kódu Marionette v1.0.2:** licence jednotlivých balíčků, deklarované platformy, podporované typy přihlášení, výchozí bezpečnostní nastavení, chybějící odesílání škálování a chybějící terminál.

**Ověřeno spuštěním:** sestavení a testy balíčků, vlastní testy, ovládání zkušebního Macu v simulátorech.

**Ověřeno na skutečném iPadu a iPhonu:** ovládání Macu a SSH terminál.

**Neověřeno:** RDP na skutečném iPhonu a iPadu. Odezva a fps jsou cíle, ne naměřené hodnoty.

## Hlavní zdroje

- [Marionette](https://github.com/TuringSoftware/Marionette) a [popis protokolu Applu](https://github.com/TuringSoftware/Marionette/blob/main/Docs/protocol/apple-screen-sharing.md)
- [Multiplatformní projekt v Xcode](https://developer.apple.com/documentation/xcode/configuring-a-multiplatform-app-target)
- [Soukromí místní sítě, TN3179](https://developer.apple.com/documentation/technotes/tn3179-understanding-local-network-privacy)
- [Poznámky k macOS 27.3](https://developer.apple.com/documentation/macos-release-notes/macos-27_3-release-notes)
- [Porovnání Apple účtů](https://developer.apple.com/support/compare-memberships/)
- [IronRDP](https://github.com/Devolutions/IronRDP)
- [Azure Artifact Signing](https://learn.microsoft.com/en-us/azure/artifact-signing/quickstart)
- [SwiftTerm](https://github.com/migueldeicaza/SwiftTerm)
