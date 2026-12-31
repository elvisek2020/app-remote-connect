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

Mac (nejdřív obraz Standardní):

- [ ] Přihlášení účtem Macu. Druhé připojení s uloženým heslem se už neptá.
- [ ] Dotyk: klepnutí, tažení, posun dvěma prsty, zvětšení štípnutím, pravé tlačítko klepnutím dvěma prsty.
- [ ] Obě volby v nabídce Zobrazení a dotyk: Přímo na obraz a Jako trackpad.
- [ ] Klávesnice na obrazovce: čeština s háčky a čárkami, lišta s ⌘, ⌥, ⌃ a šipkami, text nad klávesnicí je vidět.
- [ ] Připojená klávesnice a trackpad: psaní česky, ⌘C a ⌘V, Option+Tab přepne aplikaci na Macu, kolečko a pravé tlačítko.
- [ ] Schránka oběma směry: text z Macu do iPadu a zpět tlačítkem Vložit.
- [ ] Otočení zařízení a okno zmenšené vedle jiné aplikace.
- [ ] Odchod do jiné aplikace na půl minuty a na 5 minut: obraz se po návratu obnoví sám.
- [ ] Vypnutí a zapnutí Wi‑Fi: spojení se obnoví samo.
- [ ] Obraz Vysoký výkon: plynulost a jestli se po odpojení displeje Macu zase rozsvítí.

SSH:

- [ ] Přihlášení heslem a klíčem.
- [ ] Čeština, `tmux`, `htop`, šipky a Ctrl+C z lišty i z připojené klávesnice.
- [ ] Odchod do jiné aplikace a zpět.

Windows, až bude k čemu se připojit:

- [ ] Přihlášení, změna velikosti plochy po otočení, schránka oběma směry.

## Co poslat, když něco nejde

Stačí co jsi udělal, co se stalo a snímek obrazovky. Když aplikace spadne, zařízení připoj k Macu a otevři Xcode → Window → Devices and Simulators → View Device Logs.
