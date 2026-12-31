#!/usr/bin/env python3
"""Vyrobí licenses.txt, text okna O aplikaci: licence všeho cizího, co je v RemoteApps.exe.

Spustit po změně závislostí (potřebuje cargo, stažené balíčky NuGet a sestavenou knihovnu RDP):  Licenses/generate.py
U knihoven s volbou licencí se bere MIT, pokud ji nabízejí.
"""
import json
import os
import re
import subprocess
from pathlib import Path

HERE = Path(__file__).resolve().parent
WIN = HERE.parent
ROOT = WIN.parents[2]
NUGET = Path(os.environ.get("NUGET_PACKAGES", Path.home() / ".nuget/packages"))
TARGET = "x86_64-pc-windows-gnu"

MIT = """Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE."""

sections: list[tuple[str, str]] = []


def read(path: Path) -> str:
    text = path.read_text(encoding="utf-8-sig", errors="replace").replace("\r\n", "\n").replace("\f", "\n")
    return "\n".join(line.rstrip() for line in text.split("\n")).strip("\n")


def add(title: str, *texts: str) -> None:
    sections.append((title, "\n\n".join(texts)))


def packages() -> dict[str, str]:
    lock = json.loads((WIN / "packages.lock.json").read_text())["dependencies"]
    found = {name.lower(): item["resolved"] for group in lock.values() for name, item in group.items() if "resolved" in item}
    # Nástroje pro sestavení se do programu nedostanou.
    return {name: version for name, version in found.items() if name != "microsoft.net.illink.tasks"}


def nuget() -> None:
    known = {
        "ssh.net": ("SSH.NET", None),
        "bouncycastle.cryptography": ("Bouncy Castle", ["LICENSE.md"]),
        "microsoft.web.webview2": ("Microsoft Edge WebView2 SDK", ["LICENSE.txt", "NOTICE.txt"]),
        "microsoft.extensions.logging.abstractions": ("Microsoft.Extensions.Logging.Abstractions", ["LICENSE.TXT"]),
        "microsoft.extensions.dependencyinjection.abstractions": ("Microsoft.Extensions.DependencyInjection.Abstractions", ["LICENSE.TXT"]),
    }
    for name, version in sorted(packages().items()):
        title, files = known[name]  # Nový balíček se musí nejdřív prohlédnout.
        folder = NUGET / name / version
        if files is None:
            spec = read(folder / f"{name}.nuspec")
            assert '<license type="expression">MIT</license>' in spec
            add(f"{title} {version}", re.search(r"<copyright>(.*)</copyright>", spec)[1], MIT)
        else:
            add(f"{title} {version}", *(read(folder / file) for file in files))


def dotnet() -> None:
    config = json.loads((WIN / "obj/project.assets.json").read_text())["project"]["frameworks"]
    for item in next(iter(config.values()))["downloadDependencies"]:
        name, version = item["name"].lower(), item["version"].strip("[]").split(",")[0]
        titles = {"microsoft.netcore.app.runtime.win-x64": ".NET", "microsoft.windowsdesktop.app.runtime.win-x64": "Windows Presentation Foundation"}
        if name in titles:
            folder = NUGET / name / version
            files = [file for file in ["LICENSE.TXT", "LICENSE", "THIRD-PARTY-NOTICES.TXT"] if file in os.listdir(folder)]
            assert files
            add(f"{titles[name]} {version}", *(read(folder / file) for file in files))


def linked_crates() -> list[dict]:
    """Knihovny, které jsou opravdu v remote_rdp.dll: bez maker a pomocníků pro sestavení."""
    result = subprocess.run(["cargo", "metadata", "--locked", "--format-version", "1", "--filter-platform", TARGET],
                            cwd=ROOT / "rdp", check=True, capture_output=True, text=True)
    data = json.loads(result.stdout)
    crates = {crate["id"]: crate for crate in data["packages"]}
    nodes = {node["id"]: node for node in data["resolve"]["nodes"]}
    waiting, found = [key for key in crates if crates[key]["name"] == "remote-rdp"], set()
    while waiting:
        key = waiting.pop()
        if key in found or any("proc-macro" in target["kind"] for target in crates[key]["targets"]):
            continue
        found.add(key)
        waiting += [d["pkg"] for d in nodes[key]["deps"] if any(kind["kind"] is None for kind in d["dep_kinds"])]
    own = {"remote-rdp", "ironrdp-egfx-native"}
    return sorted((crates[key] for key in found if crates[key]["name"] not in own), key=lambda crate: crate["name"])


def rust() -> None:
    ironrdp = read(ROOT / "rdp/vendor/ironrdp-tls/LICENSE-MIT")
    texts: dict[str, tuple[str, list[str]]] = {}
    for crate in linked_crates():
        expression = crate["license"]
        assert expression and "GPL" not in expression, crate["name"]
        folder = Path(crate["manifest_path"]).parent
        files = sorted(f for f in os.listdir(folder) if f.upper().startswith(("LICEN", "COPYING", "NOTICE", "UNLICENSE")) and (folder / f).is_file())
        is_choice = "AND" not in expression and re.search(r"\bMIT\b", expression) and expression != "MIT"
        if is_choice and (mit := [f for f in files if "MIT" in f.upper()]):
            files = mit + [f for f in files if f.upper().startswith("NOTICE")]
        if files:
            text = "\n\n".join(read(folder / f) for f in files)
        elif "Devolutions" in (crate["repository"] or ""):
            text = ironrdp
        else:
            assert re.search(r"\bMIT\b", expression), crate["name"]
            text = f"Copyright (c) {', '.join(crate['authors']) or crate['name'] + ' authors'}\n\n{MIT}"
        texts.setdefault(re.sub(r"\s+", " ", text), (text, []))[1].append(f"{crate['name']} {crate['version']}")
    for text, names in sorted(texts.values(), key=lambda item: item[1][0]):
        add("Rust: " + ", ".join(names), text)


add("Marionette (Turing Software, LLC)",
    "Podle Marionette vzniklo jádro pro Sdílení obrazovky (AppleScreenSharing) a práce s obrazem v okně (RemoteDesktopInteraction). Kód je převedený do C# a upravený. Ostatní součásti, které jmenuje soubor NOTICE níže (libsrtp, libssh2, OpenSSL, LibVNCServer, BigInt), aplikace pro Windows neobsahuje.",
    read(ROOT / "vendor/marionette/NOTICE"), "Licence MIT pro remotex a rootshell-vnc:", MIT, read(ROOT / "vendor/marionette/LICENSE-APACHE"))
nuget()
add("xterm.js", read(WIN / "Terminal/web/LICENSES.txt"))
dotnet()
add("Rust, standardní knihovna", "Copyright (c) The Rust Project Contributors", MIT)
add("mingw-w64", read(HERE / "mingw-w64.txt"))
rust()

# Okno O aplikaci dělí text podle konce stránky a z prvního řádku bere název.
output = "\f".join(f"{title}\n\n{text}\n" for title, text in sections)
(HERE / "licenses.txt").write_text(output, encoding="utf-8")
print(f"{len(sections)} oddílů, {len(output.encode()) // 1024} kB")
