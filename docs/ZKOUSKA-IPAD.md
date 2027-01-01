# Zkouška na skutečném iPadu a iPhonu

## Příprava, jen poprvé

Potřebuješ iPadOS nebo iOS 26 a novější.

1. Připoj zařízení k Macu kabelem, odemkni ho a na dotaz zvol **Důvěřovat**.
2. Na zařízení otevři **Nastavení → Soukromí a zabezpečení → Režim pro vývojáře** a zapni ho. Zařízení se restartuje a po odemčení se zeptá znovu, potvrď zapnutí. Když tam položka není, otevři na Macu Xcode → Window → Devices and Simulators a chvíli počkej.
3. Nahraj aplikaci:

```bash
apple/install.sh
```

Když jsou připojená dvě zařízení, přidej část názvu, třeba `apple/install.sh ipad`.

Při prvním připojení se aplikace zeptá na přístup k místní síti. Povol ho, jinak se nepřipojí k ničemu doma. Později se dá zapnout v **Nastavení → Aplikace → RemoteApps**.

## Co projít

Odškrtnuté body u Macu a SSH prošly 31. 12. 2026 na iPadu Air (5. generace) s iPadOS 27.3.1 proti skutečnému Macu a SSH serveru, body u iPhonu tentýž den na iPhonu 17 Pro Max.

Mac (nejdřív obraz Standardní):

- [x] Přihlášení účtem Macu.
- [ ] Druhé připojení s uloženým heslem se už neptá.
- [x] Dotyk: klepnutí, tažení, posun dvěma prsty, zvětšení štípnutím, pravé tlačítko klepnutím dvěma prsty.
- [ ] Obě volby v nabídce Zobrazení a dotyk: Přímo na obraz a Jako trackpad.
- [x] Klávesnice na obrazovce: čeština s háčky a čárkami.
- [ ] Lišta nad klávesnicí s ⌘, ⌥, ⌃ a šipkami, text nad klávesnicí je vidět.
- [x] Připojená klávesnice a trackpad: psaní česky, ⌘C a ⌘V, Option+Tab přepne aplikaci na Macu, kolečko a pravé tlačítko.
- [x] Schránka oběma směry: text z Macu do iPadu a zpět tlačítkem Vložit.
- [x] Otočení zařízení a okno zmenšené vedle jiné aplikace.
- [x] Odchod do jiné aplikace na půl minuty: obraz se po návratu obnoví sám.
- [ ] Totéž po 5 minutách.
- [x] Vypnutí a zapnutí Wi‑Fi: spojení se obnoví samo.
- [x] Obraz Vysoký výkon: plynulost a jestli se po odpojení displeje Macu zase rozsvítí.

SSH:

- [x] Přihlášení heslem a klíčem.
- [x] Čeština, `tmux`, `htop`, šipky a Ctrl+C z lišty i z připojené klávesnice.
- [x] Odchod do jiné aplikace a zpět.

Windows, až bude k čemu se připojit:

- [ ] Přihlášení, změna velikosti plochy po otočení, schránka oběma směry.

iPhone, stačí co je jinak než na iPadu:

- [x] Připojení k Macu na výšku i na šířku, ovládání nezakrývá výřez ani okraj displeje.
- [x] Trackpad: prst posouvá kurzor, klepnutí kliká, dvě klepnutí po sobě a tažení posouvá okno, dva prsty posouvají stránku.
- [x] Přiblížený obraz jde za kurzorem a zavírací tlačítko okna jde trefit.
- [x] Jednou rukou: otevřít Safari, napsat adresu, zkopírovat text a zavřít okno přes ⌘W z lišty.
- [x] SSH na výšku: text je čitelný, klávesnice nezakrývá poslední řádek a v liště nad ní je bez posouvání vidět esc, ctrl, tabulátor, šipky a znaky ~ | / -.
- [ ] Nižší lišta nad klávesnicí v SSH: víc řádků textu a klávesy jdou pořád trefit.
- [ ] Po konci relace jsou tlačítka Připojit znovu a Zavřít pod sebou a stejně velká.
- [ ] Přechod z Wi‑Fi na mobilní data a zpět, jen přes VPN.

Seznam, na kterémkoli zařízení:

- [ ] Nová složka s ikonou a barvou z nabídky ⋯, podsložka z nabídky složky, až do tří úrovní.
- [ ] Podržení a tažení prstem: změna pořadí, přesun do složky a ven z ní, složka do složky, připojení na Oblíbené. Modrá čára nebo rámeček ukazuje, kam to spadne. Když podržíš moc dlouho, otevře se nabídka a tažení už nezačne.
- [ ] U dlouhého seznamu se při tažení k okraji obrazovky seznam posouvá.
- [ ] Totéž z nabídky: Pořadí → Posunout nahoru a dolů, Seřadit podle názvu, Přesunout.
- [ ] Klepnutí na záhlaví složku sbalí, podržení nabídne úpravu a smazání. Obsah smazané složky zůstane, přejde do nadřazené složky.
- [ ] Duplikovat otevře nové připojení s názvem „… – kopie“, Zrušit nic nenechá. Kopie se přihlásí bez ptaní na heslo, když jsi nezměnil server ani účet.
- [ ] Hvězda v liště ukáže jen oblíbené a pamatuje si to i po novém spuštění.
- [ ] VoiceOver: u připojení přečte druh, název a oblíbené, u složky jestli je rozbalená a v jaké je úrovni. Posunout nahoru a dolů jde z akcí.

Přístupové údaje a SSH tunely:

- [ ] Po aktualizaci ze starší verze jsou dosavadní tunely v ⋯ → SSH tunely… a připojení přes ně funguje bez nového zadávání hesla. Aktualizuj všechna zařízení brzy po sobě: starší verze se na heslo tunelu zeptá znovu.
- [ ] ⋯ → Přístupové údaje… → Převzít z připojení… Ukáže účty bez hesel a po převzetí se připojení přihlásí bez ptaní.
- [ ] Nové údaje a nový tunel rovnou z úpravy připojení: co bylo napsané, zůstane.
- [ ] Změněné heslo v údajích platí pro všechna připojení, která je používají. Když ho server odmítne, okno s heslem řekne, koho dalšího se nové heslo týká.
- [ ] Smazání údajů a tunelu vypíše připojení, kterých se dotkne. Bez tunelu se připojení nepřipojí a řekne proč.
- [ ] Zkopírovat veřejný klíč z nabídky ⋯ u klíče a přihlásit se jím na server.

Export a import, ideálně mezi iPadem a Windows a mezi iPadem a iPhonem:

- [ ] Exportovat… s hesly a klíči: zařízení chce Face ID nebo kód a soubor jde uložit do Souborů.
- [ ] Soubor poslaný přes AirDrop se klepnutím otevře v RemoteApps, po zadání hesla ukáže počty a připojení se po importu přihlásí bez ptaní.
- [ ] Druhý import stejného souboru: připojení už tu jsou a při volbě Nechat, jak jsou se nic nezmění.
- [ ] Soubor otevřený během relace počká, až ji zavřeš.

Synchronizace, potřebuje dvě zařízení se stejným účtem iCloudu a zapnutou Klíčenkou v **Nastavení → jméno → iCloud → Hesla a Klíčenka**:

- [ ] Hesla uložená před touhle verzí platí dál.
- [x] Po zapnutí na obou zařízeních je na obou všechno (iPhone a iPad, 31. 12. 2026). První přenos může trvat pár minut, další změny do minuty. Otevřená aplikace je hledá každých 30 sekund.
- [ ] Přístupové údaje i s heslem, tunely, pořadí, vnoření a oblíbené dorazí na druhé zařízení.
- [ ] Nové připojení, přejmenování i přesun do složky dorazí na druhé zařízení, stejně tak smazání.
- [ ] Připojení s heslem a s importovaným klíčem funguje i na druhém zařízení. Klíč serveru tam ověříš znovu.
- [ ] Smazání klíče nebo Zapomenout → Heslo… na jednom zařízení platí i na druhém, i když je mělo ještě před zapnutím.
- [ ] Úprava připojení na jednom zařízení sama nespustí relaci, která na druhém skončila a je pořád otevřená.
- [ ] Smazání připojení na jednom zařízení nepřeruší relaci, kterou máš k němu otevřenou na druhém.
- [ ] Heslo změněné na jednom zařízení platí po chvíli i na druhém. Když mělo každé jiné, platí to uložené později, ať synchronizaci zapneš v jakémkoli pořadí.
- [ ] Vypnutí na jednom zařízení: připojení i hesla v něm zůstanou a na druhém se nic neztratí. Připojení smazané s vypnutou synchronizací se po zapnutí vrátí a otázka před smazáním to říká předem.
- [ ] SSH klíč smazaný s vypnutou synchronizací se po zapnutí vrátí a připojení, která ho používají, se jím přihlašují dál, tady i na druhém zařízení.
- [ ] Starší export naimportovaný na dalším zařízení nepřepíše novější připojení ani hesla na ostatních, ať synchronizaci zapneš před importem, nebo po něm.
- [ ] Zařízení s vypnutou Klíčenkou na iCloudu ukazuje Zapnuto, ale nic nepřenese. Po zapnutí Klíčenky se obsah spojí.
- [ ] Mac se stejným účtem ukazuje totéž. Změny hledá, jen když je aplikace v popředí, a hned po přepnutí do ní.

## Co poslat, když něco nejde

Stačí co jsi udělal, co se stalo a snímek obrazovky. Když aplikace spadne, zařízení připoj k Macu a otevři Xcode → Window → Devices and Simulators → View Device Logs.
