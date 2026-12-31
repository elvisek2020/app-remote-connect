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

Odškrtnuté body u Macu a SSH prošly 31. 12. 2026 na iPadu Air (5. generace) s iPadOS 27.3.1 proti skutečnému Macu a SSH serveru.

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

- [ ] Připojení k Macu na výšku i na šířku, ovládání nezakrývá výřez ani okraj displeje.
- [ ] Trackpad: prst posouvá kurzor, klepnutí kliká, dvě klepnutí po sobě a tažení posouvá okno, dva prsty posouvají stránku.
- [ ] Přiblížený obraz jde za kurzorem a zavírací tlačítko okna jde trefit.
- [ ] Jednou rukou: otevřít Safari, napsat adresu, zkopírovat text a zavřít okno přes ⌘W z lišty.
- [ ] SSH na výšku: text je čitelný, klávesnice nezakrývá poslední řádek.
- [ ] Přechod z Wi‑Fi na mobilní data a zpět, jen přes VPN.

## Co poslat, když něco nejde

Stačí co jsi udělal, co se stalo a snímek obrazovky. Když aplikace spadne, zařízení připoj k Macu a otevři Xcode → Window → Devices and Simulators → View Device Logs.
