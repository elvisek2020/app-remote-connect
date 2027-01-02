# RemoteApps pro Windows

Umí tři druhy připojení, které běží v záložkách jednoho okna, a k nim odkazy na web:

- **Remote Desktop:** jiný počítač s Windows přes Vzdálenou plochu (RDP)
- **VNC / Apple Sharing:** Mac přes Sdílení obrazovky
- **Terminal / SSH:** příkazový řádek na serveru, na přání s pokračováním v `tmux`: po výpadku se vrátíš tam, kde jsi skončil
- **Web:** adresa `http` nebo `https`, třeba NAS nebo router; otevře ji výchozí prohlížeč a heslo vyplní jeho správce hesel

U připojení k Windows jde v úpravě zapnout **Sdílet složku**. Vzdálený počítač pak vybranou složku vidí jako disk `RemoteApps` a může v ní všechno číst i měnit. Do jiných složek se nedostane, ani přes odkazy v ní. Volba platí jen v tomhle počítači a pro adresu, u které vznikla: export ji nenese a import ji nezapne. Musí to být složka na disku s písmenem, ne síťová cesta `\\server\složka`.

SSH tunel zatím umí jen aplikace pro Mac, iPad a iPhone. Připojení s tunelem se tu ukáže, zachová a přenese, ale aplikace ho místo tunelu neotevře napřímo. Tunel jde v úpravě připojení vypnout.

Soubory na serveru SSH otevřeš z nabídky připojení na pravém tlačítku, nebo tlačítkem v liště terminálu:

- **Procházení a úpravy:** nová složka, přejmenování a smazání. Smazání složky s obsahem chce potvrdit a odkazy z ní ven nenásleduje.
- **Přenosy:** nahrát jde i přetažením z Průzkumníka, stahuje se tlačítkem do vybrané složky. Přenáší se po jednom pod dočasným jménem, takže na místě je vždycky celý soubor. Když tam už nějaký je, aplikace se zeptá: přepsat, nechat obojí, nebo přeskočit. Po výpadku sítě se spojení obnoví a přerušený soubor se přenese znovu od začátku. Přetáhnout soubor z okna ven do Průzkumníka ani přenést celou složku zatím nejde.
- **Přepsání** nechá souboru na serveru jeho práva. Soubor chráněný před ostatními účty zůstane chráněný i během nahrávání, a když to server neumožní, aplikace ho nepřepíše.
- **Spojení** je vlastní, aby velký přenos nezdržoval psaní v terminálu. Přihlášení z otevřeného terminálu zopakuje bez ptaní.
- Stažené soubory aplikace sama neotevírá a označí je jako stažené z internetu.

**Hlavní okno** má vlevo strom připojení a vpravo záložky:

- **Strom:** klepnutí na složku ukáže její obsah v přehledu, klepnutí na běžící připojení přepne na jeho záložku a dá mu klávesy. Když má otevřený terminál i soubory, zůstane ta záložka, která už je vidět. Procházení šipkami nechá klávesy stromu a šipka u složky ji jen sbalí nebo rozbalí. Dvojklik nebo Enter připojí. Adresa, účet a stav jsou v přehledu a v popisku řádku. Šířka panelu jde táhnout, Ctrl+B ho skryje a zase ukáže; bez něj jsou tlačítka Přidat, ⋯ a hvězda v řadě záložek a upozornění v přehledu.
- **Záložky:** první je vždy Přehled, další jsou otevřená připojení a soubory. Pořadí se mění tažením nebo Ctrl+Shift+← a →. Ctrl+Tab a Ctrl+Shift+Tab přepínají, Ctrl+W zavírá, F6 přechází mezi stromem, záložkami a obsahem. Když klávesy patří relaci, jdou i tyhle zkratky do ní, a dokud se po výpadku obnovuje, okno je nebere; ven na lištu se dostaneš Ctrl+Alt+Home.
- **Skrytá záložka** drží spojení, ale nekreslí a nedostane klávesy ani schránku. Když na něco čeká, třeba na heslo, záložka na to upozorní.
- **Vlastní okno:** tlačítkem v liště připojení nebo z nabídky záložky se připojení přesune do vlastního okna a zpátky, aniž by se přerušilo. Kdo má radši okna, vybere v Nastavení u „Otevírat připojení“ možnost „Ve vlastním okně“.
- **Zavření:** křížek záložky připojení odpojí. Zavření hlavního okna se zeptá, když je v něm něco připojené, třeba i jen soubory, a samostatná okna nechá být.

Připojení jdou roztřídit do složek, nejvýš do osmi úrovní, a označit jako oblíbená. Složky i připojení můžou mít vlastní ikonu a barvu. Pořadí se mění přetažením myší (úchyt na začátku řádku ukazuje, kde to jde), z nabídky na pravém tlačítku, nebo klávesami Alt+↑ a Alt+↓. Ctrl+D připojení duplikuje.

Hledání (Ctrl+F nebo Ctrl+K) najde připojení podle názvu, adresy i složky, bez ohledu na diakritiku. Enter připojí první výsledek, Esc hledání zruší.

Na adresu, která v seznamu není, se připojíš přes ⋯ › Rychlé připojení (Ctrl+Shift+K), třeba `jana@server.local:22` nebo `rdp://pc.local`. Nic se neuloží, ani heslo; po připojení jde přidat do seznamu tlačítkem v liště.

Účet, který používá víc připojení, stačí uložit jednou v nabídce ⋯ › Přístupové údaje a u připojení ho vybrat. Jsou tam i SSH klíče. „Převzít z připojení…“ udělá společné údaje z hesel a klíčů, které už u připojení máš. Všem připojením ve složce je nastavíš z její nabídky: okno napřed ukáže, kterých serverů se to týká. Nové připojení ve složce předvyplní údaje, které tam mají všechna stejného druhu. Přetažení do složky údaje nikdy nemění.

U SSH a Remote Desktop jde v úpravě připojení zapnout **Neověřovat server**. Aplikace pak přijme jakýkoli klíč nebo certifikát, i změněný, a na nic se neptá. Nepozná ale, když se za server někdo vydává, a pošle mu heslo, takže je to jen do sítě, které věříš. Lišta připojení to připomíná. Dřív schválený klíč zůstane a po vypnutí zase platí. Import tuhle volbu nikdy nezapne.

Když vzdálené Windows chtějí připojení předat jinému počítači, aplikace ho nenásleduje a heslo ani sdílenou složku mu nepošle. Napíše, kam spojení mělo jít, a ten počítač jde přidat jako samostatné připojení.

Všechno jde přenést mezi zařízeními jedním souborem `.remoteapps`, zašifrovaným heslem. V něm můžou být i hesla a SSH klíče. Formát dat i souboru je společný s aplikací pro Apple a popisuje ho [docs/FORMAT.md](../docs/FORMAT.md). Heslo k SSH tunelu se do Windows neimportuje, protože ho tahle aplikace nemá k čemu použít.

V ⋯ › Nastavení (Ctrl+,) jsou volby, které platí jen v tomhle počítači:

- **Otevírat připojení:** v záložce, nebo ve vlastním okně. Už otevřená zůstanou, kde jsou.
- **Zámek:** aplikace se zamkne po odchodu z ní, při nečinnosti nebo hned (Ctrl+Alt+L) a po každém spuštění. Zamčená schová všechna okna včetně rozepsaných a odemyká se přes Windows Hello, takže potřebuješ aspoň PIN. Připojení běží dál, ale nedostane klávesy, myš ani schránku. Je to zámek obrazovky, ne šifrování.
- **Obraz vzdálené plochy:** *Běžný* je výchozí. *Plynulejší* přenáší obraz grafickým kanálem RDP, *Plynulejší s H.264* v něm navíc nabídne video. Kde Windows H.264 neumí (edice N), použije se bez něj, a když video během relace přestane jít rozbalit, relace se připojí znovu bez něj. Platí od příštího připojení.
- **Měření obrazu:** malý popisek v rohu relace s Windows i s Macem ukazuje snímky a přijatá data za sekundu, data celkem, způsob přenosu a rozměr obrazu.
- **Instalace:** nainstaluje kopii, která běží bez instalace, nebo odinstaluje nainstalovanou.
- **Aktualizace:** aplikace nejvýš jednou denně zjistí na GitHubu, jestli není novější verze, a napíše to nad seznam, bez něj do přehledu. Posílá jen svůj název a verzi a stahuje, až když na to klikneš. Hned to zjistíš v ⋯ › Zkontrolovat aktualizace.
- **Soubory `.remoteapps`:** tlačítkem nastavíš, že je otevře dvojklik.

Aplikace běží u každého uživatele jen jednou. Další spuštění ukáže tu, která už běží, a předá jí soubor k otevření.

## Instalace, aktualizace a odinstalace

Jeden soubor `RemoteApps-Windows.exe` z [vydání na GitHubu](https://github.com/elvisek2020/app-remote-connect/releases/latest) je instalátor i aplikace. Práva správce nepotřebuje.

- **Instalace:** po spuštění nabídne, že se nainstaluje do `%LOCALAPPDATA%\Programs\RemoteApps`, přidá se do nabídky Start a na přání i na plochu. Kdo vybere „Spustit bez instalace“, toho se už neptá a nainstalovat ji může později v Nastavení. Data jsou jinde, takže připojení, hesla i nastavení zůstanou oběma způsobům společné. Spouštěj ji normálně, ne jako správce: okno instalace na to upozorní a aplikaci pak samo neotevře.
- **Přechod ze starší verze bez instalace:** po instalaci smaž i starý soubor a jeho zástupce nebo připnutou ikonu. Jinak by se přes ně dál otevírala stará verze, hlásila novou a při ukládání by zahodila volby, které ještě nezná.
- **Novější soubor** nainstalovanou verzi aktualizuje, starší ji nepřepíše. Když aplikace běží, instalace i „Spustit bez instalace“ počkají, až ji zavřeš. Samy ji neukončí.
- **Aktualizace z aplikace:** v pruhu nad seznamem **Aktualizovat** novou verzi stáhne a ověří, **Restartovat a aktualizovat** ji vymění a znovu otevře. Na otevřená připojení a rozdělané přenosy se předtím zeptá. Když nová verze do minuty nenaběhne, vrátí se a spustí ta původní a řekne to. Funguje to i bez instalace, na místě, kde program leží. Kam se nedá zapisovat, tam jen ověří podpis vydání a otevře jeho stránku.
- **Odinstalace:** v Nastavení Windows › Aplikace nebo v Nastavení aplikace. Připojení, hesla a SSH klíče v počítači nechá, pokud nezaškrtneš, že se mají smazat taky. Se zapnutým zámkem k tomu potřebuje ověření přes Windows Hello.

**Podpis:** vedle programu je ve vydání soubor `RemoteApps-Windows.exe.sig` s jeho verzí, velikostí a otiskem SHA-256, podepsaný klíčem autora (ECDSA P-256). Veřejná část klíče `signing-key.pub` je uvnitř programu a nejde změnit nastavením ani parametrem. Aplikace nainstaluje jen soubor, který podpisu přesně odpovídá a je novější než ona. Vydání bez podpisu nenabídne ani ke stažení, jen před ním varuje. Podpis dělá [`sign.sh`](sign.sh), při vydání ho spouští `apple/publish.sh`. Windows tenhle podpis neznají, takže před prvním spuštěním nejspíš varují. První soubor stažený v prohlížeči tedy ověřený není, kontrolují se až aktualizace z aplikace.

Parametry příkazové řádky: `--install` ukáže instalaci, `--uninstall` odinstalaci. `--after-update` a `--update-failed` si aplikace předává sama při aktualizaci.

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
| `src/RemoteApps.Kit` | Připojení, složky, přístupové údaje, export a import, hesla, relace, klávesnice, schránka, soubory na serveru a fronta přenosů, zámek, hledání, ověření a výměna nové verze; bez závislosti na Windows |
| `src/RemoteApps.Ssh` | SSH spojení, terminál, soubory (SFTP) a klíče nad SSH.NET |
| `src/RemoteApps.Rdp` | RDP relace nad knihovnou `remote_rdp.dll` ze složky `rdp` |
| `src/RemoteApps.Win` | Okna (WPF), terminál (xterm.js), instalace a volání Windows |

Výstupy sestavení jsou v `windows/artifacts.nosync`, protože složky s příponou `.nosync` iCloud vynechává.

Data jsou v `%LOCALAPPDATA%\RemoteApps`: připojení v `Profiles`, složky ve `Folders`, přístupové údaje v `Logins`, tunely v `Tunnels`, otisky serverů v `known-hosts.json` a volby i cesty ke sdíleným složkám v `settings.json`. Heslo v nich žádné není. Když se `settings.json` nedá přečíst, aplikace to po spuštění řekne, protože s ním mohl přestat platit i zámek. Poškozený soubor nechá vedle jako `settings.damaged-….json` a co z něj jde přečíst, platí dál. SSH klíče jsou tamtéž v `Keys` zašifrované pro účet Windows (DPAPI). Hesla jsou ve Správci přihlašovacích údajů, u připojení pod `RemoteApps/screen-sharing/<id>` a u přístupových údajů pod `RemoteApps/login/<id>`.

Vzorové soubory `testing/export/sample.remoteapps`, `sample-2.remoteapps` a `sample-3.remoteapps` a případy uspořádání složek v `testing/export/tree-cases.json` jsou společné s aplikací pro Apple.

### Okna ve Wine

Okna jde vyfotit i bez Windows, ve Wine v Dockeru (postup je v [testing/windows/Dockerfile](../testing/windows/Dockerfile)). Ověření podpisu (ECDSA) tam nefunguje, takže aktualizaci jde vyzkoušet jen s upravenou kopií zdrojáků. Písma ikon tam chybí, takže se místo ikon ukazují čtverečky, a nově otevřené okno je někdy černé, dokud se nad ním nepohne myš. Skutečné Windows to nenahrazuje.

## Zkouška na skutečných Windows

Na skutečných Windows funguje připojení ke skutečnému Macu i SSH terminál včetně české diakritiky (31. 12. 2026). Připojení RDP z aplikace ke skutečným Windows funguje (1. 1. 2027); nové režimy obrazu a sdílená složka jsou zatím vyzkoušené jen proti zkušebním serverům. Instalace, aktualizace a odinstalace jsou zatím vyzkoušené jen ve Wine. Aplikace nemá certifikát, který by Windows znaly, takže při prvním spuštění nejspíš varují.

**Hlavní okno, složky a přenos**

1. **Hlavní stránka:** bez připojení obrázek a čtyři stejně velká tlačítka. Vyzkoušet i nejmenší okno (760 × 500) a měřítko 150 %: nic se neuřízne a lišty se případně zalomí.
2. **Složky:** založit i podsložku, změnit ikonu, barvu a umístění, sbalit (Enter, mezerník, šipky vlevo a vpravo), smazat složku. Její obsah zůstane.
3. **Přetahování:** změnit pořadí připojení i složek, přetáhnout do složky, do Oblíbených a pod seznam. Čára nebo rámeček ukazuje, kam položka spadne, u kraje se seznam posouvá, Esc tažení zruší. Vyzkoušet i dotykem a při měřítku 150 %.
4. **Oblíbené:** přidat, zapnout a vypnout filtr hvězdou nahoře.
5. **Přístupové údaje:** převzít z připojení a připojit se bez zadávání hesla. Zadat špatné a pak správné heslo: okno řekne, do kterých údajů se uloží.
6. **Editor:** vejde se bez posouvání i při 1366×768 a měřítku 150 %.
7. **Ikony a barvy:** ve Windows 10 i 11 se místo žádné ikony neukáže čtvereček. Barvy se změní hned po přepnutí světlého a tmavého režimu.
8. **Export a import:** přenést připojení s hesly, přístupovými údaji a klíčem na druhé zařízení, i mezi Windows a Macem, a připojit se bez zadávání hesla. Souhrn a výsledek se překreslí hned. Po importu do prázdné aplikace fungují v seznamu hned šipky a Enter.
9. **Čtečka obrazovky:** strom ohlásí jako strom, složku s úrovní a s tím, jestli je sbalená, a umí ji rozbalit. Záložky ohlásí jako záložky i se stavem. Přečte i názvy ikon a barev a cestu v přehledu.
10. **Hledání:** Ctrl+F, psát bez diakritiky, šipkami vybrat, Enter připojí, Esc vrátí celý seznam. Neznámá adresa nabídne rychlé připojení.
11. **Rychlé připojení:** druh se odhadne podle adresy a jde přepnout. Okno na heslo uložení nenabízí, po připojení je v liště „Uložit připojení“ a uložené se příště na heslo zeptá.
12. **Údaje pro složku:** pravé tlačítko na složce, seznam serverů i z podsložek, odškrtnuté zůstane beze změny.
13. **Web:** adresa bez `https://` se doplní, otevře se výchozí prohlížeč. Adresa se jménem nebo heslem nejde uložit.
14. **Zámek:** zapnout, vypnout i prodloužit čas chce Windows Hello, po zrušení zůstane, co bylo. Zamknout s otevřenou relací RDP, terminálem, rozepsaným oknem, hlášením i výběrem souboru: všechno zmizí, i z hlavního panelu a Alt+Tab, a po odemčení je to zpátky na svém místě, i na celé obrazovce a na druhém monitoru. Zamčená relace běží dál a nepřenáší schránku. Na pozadí se zamkne potichu a po návratu se na Windows Hello zeptá sama. Vyzkoušet i obličejem, po Win+L a po probuzení počítače. Vyzkoušet ve Windows 10 i 11.
15. **Nečinnost:** s nastavenými 5 minutami se aplikace nezamkne, když se v relaci celou dobu jen píše.
16. **Druhé spuštění:** ukáže běžící aplikaci, i minimalizovanou a zamčenou. Dvojklik na soubor `.remoteapps` otevře import, při rozepsaném okně až po jeho zavření. Když první kopie stojí (třeba pozastavená ve Sledování prostředků), druhá to do několika sekund napíše.
17. **Nová verze:** starší program ukáže pruh s tlačítkem Aktualizovat. Podrobně to zkouší další oddíl.
18. **Vzhled připojení:** v úpravě vybrat ikonu a barvu, pak zpátky „Podle druhu“. Změní se v seznamu, v oblíbených i v hledání.
19. **Úchyt:** ukáže se na řádku pod myší a na vybraném, kurzor nad ním je ruka a jde za něj táhnout. V oblíbených a ve výsledcích hledání úchyt není.

**Instalace, aktualizace a odinstalace**

Vyzkoušet ve Windows 10 i 11, pokud možno i s účtem, který má ve jméně mezeru a diakritiku.

1. **První spuštění:** soubor stažený prohlížečem. Windows varují, po potvrzení se ukáže instalace. Nainstalovaná kopie se pak spouští bez varování.
2. **Po instalaci:** aplikace je v nabídce Start, na přání na ploše, a v Nastavení › Aplikace s verzí, velikostí a ikonou. Dvojklik na `.remoteapps` otevře nainstalovanou.
3. **Spustit bez instalace:** příště se už neptá. Z Nastavení jde nainstalovat a připojení zůstanou.
4. **Přechod ze starší verze:** nechat ji běžet a spustit nový soubor. Instalace požádá o zavření a pak sama pokračuje. Vyzkoušet i s verzí 20270101.0919, která ještě nepozná, že už běží. Okno připomene, že starý soubor a zástupce se mají smazat.
5. **Aktualizace:** stáhnout, zrušit, stáhnout znovu a restartovat. Nová verze se otevře v popředí a řekne, že je aktualizovaná. Ve složce nezůstane `RemoteApps.exe.old` ani `.tmp` a v Nastavení › Aplikace je nové číslo.
6. **Aktualizace s otevřeným připojením:** zeptá se, po Zrušit připojení běží dál. Po potvrzení se druhá strana o odpojení dozví hned. Vyzkoušet s RDP, terminálem i přenosem souborů.
7. **Aktualizace se zámkem:** po restartu je aplikace zamčená.
8. **Antivirus:** se zapnutým Defenderem i jiným antivirem výměna projde. Když nový soubor zablokuje, zůstane původní verze.
9. **Odinstalace:** z Nastavení Windows i z aplikace, i když běží. Zmizí zástupci, položka v Nastavení i složka programu. Bez zaškrtnutí zůstanou připojení a hesla, se zaškrtnutím zmizí i ze Správce přihlašovacích údajů.
10. **Odinstalace s daty a zámkem:** chce Windows Hello, po zrušení se nesmaže nic.
11. **Správa počítače:** kde je zakázané spouštět programy z profilu, instalace to napíše a nic po sobě nenechá.
12. **Spuštění jako správce:** instalace na to upozorní a po ní se aplikace sama neotevře. Z nabídky Start pak běží s běžnými právy a jde do ní přetáhnout soubor z Průzkumníka.
13. **Vypnutí Windows** s otevřeným oknem instalace i odinstalace: žádné hlášení o chybě.

**Záložky a okna**

1. **Klepnutí ve stromu:** na běžícím připojení přepne záložku a hned se do ní píše. Podržená šipka dolů přes běžící připojení je nepřepíná jedno po druhém a klávesy nechá stromu. Šipka dolů a hned Ctrl+Tab ukáže relaci a ta zůstane. U připojení s terminálem i soubory nechá klepnutí tu záložku, která už je vidět. Sbalit šipkou složku nad vybranou položkou a klepnout na její název: přehled ukáže ji, ne tu podsložku.
2. **Přepínání:** s více relacemi RDP, Mac a SSH Ctrl+Tab ze stromu; po puštění Ctrl píše ta, která je vidět. Klávesa držená při přepnutí myší se v původní relaci pustí, Ctrl, Alt ani Shift nikde nezůstanou stisknuté.
3. **Skrytá relace:** nic nepřijímá ani do ní nejde schránka, po návratu je obraz hned celý. Terminál mezitím zpracoval výstup. Skrytá relace, která se ptá na heslo, má u záložky vykřičník a klávesnici nevezme.
4. **Terminál do vlastního okna a zpátky:** tlačítkem i z nabídky záložky. Zůstane obsah i historie, `htop` běží dál, nové přihlášení není, píše se hned bez klepnutí a funguje diakritika i vložení. Zopakovat několikrát, i mezi monitory s různým měřítkem.
5. **Plocha do vlastního okna a zpátky:** obraz má po chvíli správnou velikost a je ostrý, kolečko i zkratky fungují.
6. **Zavření hlavního okna:** s otevřenou záložkou se zeptá „Odpojit N připojení?“, i když jsou v ní jen připojené soubory bez přenosu. Terminál přesunutý předtím do vlastního okna běží dál a reaguje na klávesy. „Vrátit do záložky“ pak otevře hlavní okno znovu. Otázku nechat otevřenou, zamknout aplikaci a zvolit Ukončit a Přesto ukončit: program skončí bez chybového hlášení. Po zamčení a odemčení je otázka zpátky a odpověď platí. Totéž zkusit s odhlášením Windows a s přenosem souborů ve vlastním okně.
7. **Klávesy terminálu v záložce:** klepnout do něj a v `bash` zkusit Ctrl+W, Ctrl+B, Ctrl+K, Ctrl+F, Ctrl+Tab a F6. Všechny dostane terminál, záložka se nezavře a panel zůstane. Pak projít strom šipkami až na běžící terminál, klepnout do terminálu, psát a mezitím nechat spadnout jiné spojení: klávesy zůstanou terminálu. Po zavření záložky křížkem píše ta sousední.
8. **Výpadek při psaní:** v záložce RDP vypnout síť a stisknout Ctrl+W, Tab, Ctrl+Tab, šipky, mezerník a Enter. Záložka se nezavře, tlačítko „Odpojit“ se nevybere a po obnovení se píše dál. Ctrl+Alt+Home mezitím vede na lištu, hlasitost a Alt+F4 fungují. Totéž ve vlastním okně.
9. **Panel:** tažení šířky a Ctrl+B s otevřenou relací RDP změní vzdálenou plochu jen jednou, až po puštění myši. Šířka i sbalení přežijí nové spuštění. Se schovaným panelem jdou v řadě záložek otevřít nabídky Přidat a ⋯.
10. **Celá obrazovka ze záložky:** zmizí strom i záložky, po návratu je všechno zpátky, i na druhém monitoru a z maximalizovaného okna.
11. **Hodně záložek:** řada se posouvá kolečkem, šipka vpravo ukáže seznam všech, pořadí jde měnit tažením. Prostřední tlačítko myši záložku zavře.
12. **Otevírat připojení:** v Nastavení vybrat „Ve vlastním okně“. Nové připojení má vlastní okno, otevřené záložky zůstanou.
13. **Velká knihovna:** asi 2000 připojení a 500 složek až v osmi úrovních. Posouvání, sbalování a hledání jsou plynulé a z názvu na nejhlubší úrovni je i v nejužším panelu něco vidět.
14. **Vysoký kontrast:** vybraný řádek a záložka jsou čitelné.

**SSH terminál**

1. **První připojení:** ukáže otisk klíče serveru, po schválení se zeptá na heslo a objeví se terminál.
2. **Klávesy:** diakritika a zvláštní znaky fungují (31. 12. 2026). Zbývají šipky a F1 až F12 ve `vim` nebo `htop`.
3. **Kopírování:** Ctrl+C s výběrem kopíruje, bez výběru přeruší program. Ctrl+V a pravé tlačítko vloží, více řádků až po potvrzení.
4. **Okno:** změna velikosti, Alt+F4 (v záložce zavírá hlavní okno i s jeho otázkou), Ctrl+Alt+Home na lištu a Esc zpět, Alt+Tab jinam a zpět, světlý a tmavý režim.
5. **Klíče:** přihlášení klíčem zařízení a importovaným klíčem ze souboru i ze schránky.
6. **Výpadek:** vypnout a zapnout Wi-Fi. Spojení se obnoví samo a na nic se neptá.
7. **`tmux`:** zapnout v úpravě připojení, spustit `htop` a vypnout Wi-Fi. Po obnovení běží dál, stejně tak po zavření okna a novém připojení. Na serveru bez `tmux` se otevře běžný terminál a řekne to.
8. **Neověřovat server:** zapnout u serveru s jiným zapamatovaným klíčem. Připojí se bez ptaní a v liště je „Server se neověřuje“. Po vypnutí se změněný klíč zase zablokuje.

**Soubory přes SSH**

1. **Otevření:** z otevřeného terminálu bez dalšího ptaní na heslo, ze seznamu s otázkou jako u terminálu.
2. **Přenosy:** stáhnout a nahrát víc souborů, i přetažením z Průzkumníka, vyzkoušet všechny tři odpovědi u existujícího souboru a zrušení. Nikde nezůstane soubor `.remoteapps-….tmp`.
3. **Velký soubor:** při přenosu aspoň 1 GB jde v terminálu k témuž serveru normálně psát.
4. **Výpadek:** během přenosu vypnout a zapnout Wi-Fi. Spojení se obnoví ve stejné složce a soubor se přenese celý.
5. **Stažený program:** před spuštěním se na něj Windows zeptají jako na soubor z internetu.
6. **Zámek:** přenos v zamčené aplikaci doběhne. Ukončení ze zamčeného okna na běžící přenos upozorní.
7. **Smazání připojení:** při běžícím přenosu se na něj zeptá už potvrzení smazání. Po Ne nezmizí nic, po Ano se záložka nebo okno zavře bez další otázky.
8. **Úprava připojení:** během výpadku, kdy soubory čekají, změnit název připojení a připojit se znovu. Přenosy pokračují. Po změně adresy se zruší a aplikace to řekne.
9. **Nedostupná síťová jednotka:** nahrávat z ní a odpojit ji. Ostatní okna jdou dál ovládat.

**Vzdálená plocha (RDP)**

1. **První připojení:** schválení certifikátu, pak přihlášení účtem `POČÍTAČ\uživatel` i e-mailem účtu Microsoft.
2. **Obraz:** ostrý při měřítku 100, 150 a 200 %, správně i po změně velikosti okna, na celé obrazovce a po přesunu na jiný monitor.
3. **Klávesy:** české QWERTZ i QWERTY, Caps Lock a Num Lock, nabídka zkratek (Ctrl+Alt+Del a další).
4. **Schránka:** text oběma směry včetně diakritiky.
5. **Neověřovat server:** připojí se bez otázky na certifikát i po jeho změně. Počítač s vypnutým NLA aplikace odmítne dál.
6. **Obraz vzdálené plochy:** všechny tři volby v Nastavení, se zapnutým měřením. V rohu má být *běžný obraz*, *grafický kanál* a při videu *H.264*. Porovnat snímky za sekundu a přijatá data při posouvání textu a při videu, barvy a ostrost drobného barevného textu. Změnit velikost okna, přejít na celou obrazovku a nechat relaci běžet aspoň půl hodiny.
7. **H.264 chybí:** v edici N bez Media Feature Packu to Nastavení napíše a relace běží bez něj.
8. **Sdílená složka:** zapnout v úpravě. Ve vzdáleném Průzkumníku je disk `RemoteApps`, soubory s diakritikou v názvu jdou číst, zapsat, přejmenovat i smazat oběma směry. Zkopírovat soubor nad 4 GB a mezitím normálně pracovat.
9. **Hranice složky:** do sdílené složky dát spojku (`mklink /J`) vedoucí ven. Vzdálený počítač se přes ni nikam nedostane.
10. **Složka, která chybí:** sdílet složku na flash disku a vytáhnout ho. Připojení se povede a řekne, že běží bez složky. Totéž, když přesměrování disků zakazuje vzdálený počítač.
11. **Jen kde má být:** jiné připojení a rychlé připojení disk nemají. Po změně adresy importem se složka přestane sdílet.
12. **Předání jinému počítači:** ve farmě se Zprostředkovatelem připojení relace skončí s vysvětlením a jménem cíle, neobnovuje se a na cíli není pokus o přihlášení.

**Mac** (okno relace se kvůli RDP přepracovalo)

1. **Čeština:** ě š č ř ž ý á í é, háček a čárka s velkým i malým písmenem, AltGr, Caps Lock, numerická klávesnice.
2. **Klávesy pro Mac:** Ctrl+C a Ctrl+V, Alt+Tab, Ctrl+Tab. Po přepnutí do jiného programu tam musí Ctrl, Alt, Shift i klávesa Windows fungovat normálně, i po Win+L.
3. **Cesta ven z obrazu:** Ctrl+Alt+Home přejde na lištu, Ctrl+Alt+Enter přepne celou obrazovku.
4. **Skutečný Mac:** přihlášení, špatné a pak správné heslo, plynulost, dva displeje, kurzor.
5. **Schránka:** text oběma směry včetně diakritiky a emoji. Heslo ze správce hesel se přenést nemá.
6. **Výpadek:** vypnout a zapnout Wi-Fi, uspat a probudit počítač. Připojení se má obnovit bez ptaní na heslo.
7. **Měření obrazu:** zapnout v Nastavení při otevřené relaci, popisek se ukáže do sekundy a myš pod ním dál ovládá Mac.
