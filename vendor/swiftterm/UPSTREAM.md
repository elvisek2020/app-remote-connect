# Původ

Emulátor terminálu [SwiftTerm](https://github.com/migueldeicaza/SwiftTerm), verze v1.99.6, commit `2ac12e98be`, licence MIT (viz `LICENSE`). Převzatá je jen složka `Sources/SwiftTerm` bez dokumentace.

Rozdíly proti originálu:

- `Package.swift` je náš. Originál při sestavení spouští doplněk, který se v Xcode musí ručně povolit, a stahuje balíčky pro jiné platformy.
- `SwiftTermBuildInfo.swift` a `SwiftTermTerminfo.swift` originál vytváří až při sestavení. Tady jsou uložené hotové, vytvořil je jeho vlastní generátor.
- Výchozí kurzor nebliká (`TerminalOptions.default`, označeno slovem `RemoteApps`). Programy si blikání můžou zapnout samy.
- `THIRD_PARTY.md` je náš: licence částí, které SwiftTerm převzal odjinud.
