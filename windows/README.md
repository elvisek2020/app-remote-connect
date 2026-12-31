# RemoteApps pro Windows

První verze: připojení k Macu přes Sdílení obrazovky. RDP, SSH terminál a SSH tunel zatím umí jen aplikace pro Mac, iPad a iPhone.

## Sestavení

Stačí .NET SDK 11, funguje i na Macu. Výsledek je jeden soubor `windows/out/RemoteApps.exe` (Windows 10 a 11, x64), který nic dalšího nepotřebuje.

```bash
windows/build.sh
```

```bash
dotnet test windows/RemoteApps.slnx
```

Jádro proti zkušebnímu Macu (potřebuje macOS s Xcode):

```bash
testing/mac/test.sh
```

| Složka | Obsah |
|---|---|
| `src/Rfb.Core` | Protokol Sdílení obrazovky, přepis z Marionette (Apache-2.0) |
| `src/Rfb.Cli` | `rfb-cli`: snímek obrazovky, opakovaná přihlášení, měření rychlosti, fuzzing |
| `src/RemoteApps.Kit` | Profily, hesla, relace, klávesnice, schránka; bez závislosti na Windows |
| `src/RemoteApps.Win` | Okna (WPF) a volání Windows |

Profily jsou v `%LOCALAPPDATA%\RemoteApps\Profiles`, hesla ve Správci přihlašovacích údajů.

## Zkouška na skutečných Windows

Připojení ke skutečnému Macu na skutečných Windows funguje (31. 12. 2026). Podrobně zbývá projít body níže. Aplikace není podepsaná, takže Windows při prvním spuštění nejspíš varují.

1. **Ukázka bez sítě:** `RemoteApps.exe -demo`. Míč se pohybuje plynule, ikony v tlačítkách nejsou prázdné čtverečky, text je ostrý i na druhém monitoru.
2. **Čeština:** ě š č ř ž ý á í é, háček a čárka s velkým i malým písmenem, AltGr (@ # & { }), Caps Lock, numerická klávesnice.
3. **Klávesy pro Mac:** Ctrl+C a Ctrl+V, Alt+Tab, Ctrl+Tab. Po přepnutí do jiného programu tam musí Ctrl, Alt, Shift i klávesa Windows fungovat normálně, i po Win+L.
4. **Cesta ven z obrazu:** Ctrl+Alt+Home přejde na lištu, Ctrl+Alt+Enter přepne celou obrazovku.
5. **Skutečný Mac:** přihlášení, špatné a pak správné heslo, plynulost, dva displeje, kurzor.
6. **Schránka:** text oběma směry včetně diakritiky a emoji. Heslo ze správce hesel se přenést nemá.
7. **Výpadek:** vypnout a zapnout Wi-Fi, uspat a probudit počítač. Připojení se má obnovit bez ptaní na heslo.
