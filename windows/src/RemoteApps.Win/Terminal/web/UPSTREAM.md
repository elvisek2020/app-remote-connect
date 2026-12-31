# xterm.js

Soubory jsou beze změny z balíčků na registry.npmjs.org, licence MIT (`LICENSES.txt`). Kontrolní součet balíčku odpovídá údaji `dist.integrity` v registru.

| Soubor | Balíček a verze | SHA-512 balíčku | SHA-256 souboru |
|---|---|---|---|
| `xterm.js` | @xterm/xterm 6.0.0 | `sha512-TQwDdQGtwwDt+2cgKDLn0IRaSxYu1tSUjgKarSDkUM0ZNiSRXFpjxEsvc/Zgc5kq5omJ+V0a8/kIM2WD3sMOYg==` | `14903579ff54664cd72f8e8699e6961a6272c21863ec1c3b118cdc8af5d4a972` |
| `xterm.css` | @xterm/xterm 6.0.0 | `sha512-TQwDdQGtwwDt+2cgKDLn0IRaSxYu1tSUjgKarSDkUM0ZNiSRXFpjxEsvc/Zgc5kq5omJ+V0a8/kIM2WD3sMOYg==` | `854a7c0fb70e8b1a083c16797ab827299fb18744f5ad34f227b48337e33293c6` |
| `addon-fit.js` | @xterm/addon-fit 0.11.0 | `sha512-jYcgT6xtVYhnhgxh3QgYDnnNMYTcf8ElbxxFzX0IZo+vabQqSPAjC3c1wJrKB5E19VwQei89QCiZZP86DCPF7g==` | `ba3ea256ce0620a0992a197d6c9baea64823fc93d8da07a9e366ca9943c18527` |
| `addon-web-links.js` | @xterm/addon-web-links 0.12.0 | `sha512-4Smom3RPyVp7ZMYOYDoC/9eGJJJqYhnPLGGqJ6wOBfB8VxPViJNSKdgRYb8NpaM6YSelEKbA2SStD7lGyqaobw==` | `b74864125ef3889753b94e61eb4dabb99b2a27f920f0c9a7bd53cbe6d10f032a` |
| `addon-unicode11.js` | @xterm/addon-unicode11 0.9.0 | `sha512-FxDnYcyuXhNl+XSqGZL/t0U9eiNb/q3EWT5rYkQT/zuig8Gz/VagnQANKHdDWFM2lTMk9ly0EFQxxxtZUoRetw==` | `72353b5178e1a7382716df1cfedf8ab070eea655d38995bb9f4f284fe56e2f2b` |

`terminal.html`, `terminal.css` a `terminal.js` jsou naše. Při výměně verze zkontroluj, že xterm pořád vkládá styly jen přes `document.createElement('style')` a `setAttribute('style', …)`: na tom stojí `allowTerminalStyles` a přísné zásady stránky.
