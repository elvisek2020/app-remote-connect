#!/usr/bin/env python3
"""Vyrobí apple/THIRD_PARTY_LICENSES.md: licence všeho cizího, co je v aplikaci pro Mac, iPhone a iPad. Je v ní přibalený a vede
na něj odkaz z O aplikaci.

Spustit po změně závislostí (potřebuje cargo, vendor/bootstrap.sh a internet, nebo kopii BigInt):
    apple/licenses.py [složka se zdrojáky BigInt]
Obdoba windows/src/RemoteApps.Win/Licenses/generate.py. U knihoven s volbou licencí se bere MIT, pokud ji nabízejí.
"""
import json
import os
import re
import subprocess
import sys
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
VENDOR = ROOT / "vendor/marionette"
TARGETS = ["aarch64-apple-darwin", "aarch64-apple-ios"]
# Znění MIT má v repozitáři už druhý skript, ale ten při načtení rovnou píše svůj soubor.
MIT = re.search(r'^MIT = """(.*?)"""', (ROOT / "windows/src/RemoteApps.Win/Licenses/generate.py").read_text(encoding="utf-8"), re.S | re.M)[1]

sections: list[tuple[str, str]] = []
"""Řádky přehledu: název, verze, licence, použití."""
overview: list[tuple[str, str, str, str]] = []


def read(path: Path) -> str:
    text = path.read_text(encoding="utf-8-sig", errors="replace").replace("\r\n", "\n").replace("\f", "\n")
    return "\n".join(line.rstrip() for line in text.split("\n")).strip("\n")


def add(title: str, version: str, license: str, use: str, *texts: str) -> None:
    overview.append((title, version, license, use))
    sections.append((f"{title} {version}".strip(), "\n\n".join(texts)))


def big_int() -> tuple[str, str]:
    """BigInt stahuje Swift, v repozitáři není. Bere se přesně ta verze, kterou zamyká balíček."""
    pins = json.loads((VENDOR / "Packages/AppleScreenSharing/Package.resolved").read_text())["pins"]
    pin = next(pin for pin in pins if pin["identity"] == "bigint")
    revision, version = pin["state"]["revision"], pin["state"]["version"]
    git = lambda *arguments: subprocess.run(["git", *arguments], check=True, capture_output=True, text=True).stdout
    with tempfile.TemporaryDirectory() as folder:
        source = sys.argv[1] if len(sys.argv) > 1 else folder
        if source == folder:
            git("-C", folder, "init", "-q")
            git("-C", folder, "fetch", "-q", "--depth", "1", pin["location"], revision)
        return version, git("-C", source, "show", f"{revision}:LICENSE.md").strip()


def linked_crates() -> list[dict]:
    """Knihovny, které jsou opravdu v knihovně RDP: bez maker a pomocníků pro sestavení."""
    linked = {}
    for target in TARGETS:
        result = subprocess.run(["cargo", "metadata", "--locked", "--format-version", "1", "--filter-platform", target],
                                cwd=ROOT / "rdp", check=True, capture_output=True, text=True)
        data = json.loads(result.stdout)
        crates = {crate["id"]: crate for crate in data["packages"]}
        nodes = {node["id"]: node for node in data["resolve"]["nodes"]}
        waiting, found = [key for key in crates if crates[key]["name"] == "remote-rdp"], set()
        while waiting:
            key = waiting.pop()
            if key in found or any("proc-macro" in item["kind"] for item in crates[key]["targets"]):
                continue
            found.add(key)
            waiting += [d["pkg"] for d in nodes[key]["deps"] if any(kind["kind"] is None for kind in d["dep_kinds"])]
        linked |= {key: crates[key] for key in found}
    own = {"remote-rdp", "ironrdp-egfx-native"}
    return sorted((crate for crate in linked.values() if crate["name"] not in own), key=lambda crate: (crate["name"], crate["version"]))


def without_mit(text: str) -> str | None:
    """Jen řádky s autory, když je zbytek přesně běžná licence MIT. Její znění pak stačí v souboru jednou."""
    words = lambda value: re.sub(r"[\s\"“”'`*]+", " ", value).strip().lower()
    lines = text.split("\n")
    start = next((i for i, line in enumerate(lines) if line.strip().lower().startswith("permission is hereby granted")), None)
    if start is None or words("\n".join(lines[start:])) != words(MIT):
        return None
    title = re.compile(r"^(#+ *)?(the )?mit license( \(mit\))?:?$|^license$", re.I)
    return "\n".join(line.strip() for line in lines[:start] if line.strip() and not title.match(line.strip()))


def rust() -> None:
    shared: list[str] = []
    count = 0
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
        count += len(names)
        authors = without_mit(text)
        if authors is None:
            sections.append(("Rust: " + ", ".join(names), text))
        else:
            shared.append("\n".join([", ".join(names), *("    " + line for line in authors.split("\n") if line)]))
    sections.append(("Rust: knihovny s licencí MIT", "\n".join(shared) + "\n\n" + MIT))
    overview.append(("Knihovny v Rustu, hlavně IronRDP", f"{count} knihoven", "MIT, Apache-2.0, BSD, ISC a další volné", "Vzdálená plocha (RDP)"))


add("Marionette", "1.0.2", "Apache-2.0", "Sdílení obrazovky Macu, obraz a spojení",
    "Balíčky z Marionette (Turing Software, LLC) jsou převzaté s vlastními úpravami, které popisuje vendor/marionette/UPSTREAM.md. Soubor NOTICE níže patří k celému původnímu projektu; LibVNCServer ani jiný kód pod GPL v aplikaci není. Knihovna libssh2 je proti údaji v NOTICE upravená podle vendor/marionette/Patches/libssh2.patch.",
    read(VENDOR / "NOTICE"), "Licence MIT pro remotex a rootshell-vnc:", MIT, read(VENDOR / "LICENSE-APACHE"))
version = dict(re.findall(r"^(MAJOR|MINOR|PATCH)=(\d+)", (VENDOR / "ThirdParty/openssl/VERSION.dat").read_text(), re.M))
add("OpenSSL", "{MAJOR}.{MINOR}.{PATCH}".format(**version), "Apache-2.0", "šifrování pro SSH",
    "Copyright (c) 1998-2026 The OpenSSL Project Authors", read(VENDOR / "ThirdParty/openssl/LICENSE.txt"))
libssh2, libsrtp = VENDOR / "Packages/SwiftSSH2/Sources/CLibSSH2/libssh2", VENDOR / "Packages/SwiftSRTP/Sources/CLibSRTP/libsrtp"
add("libssh2", re.search(r'LIBSSH2_VERSION +"([^"]+)"', read(libssh2 / "include/libssh2.h"))[1], "BSD-3-Clause", "SSH", read(libssh2 / "COPYING"))
add("libsrtp", re.search(r"AC_INIT\(\[libsrtp2\],\[([^]]+)", read(libsrtp / "configure.ac"))[1], "BSD-3-Clause", "šifrování obrazu z Macu", read(libsrtp / "LICENSE"))
number, text = big_int()
add("BigInt", number, "MIT", "přihlášení k Macu", text)
add("SwiftTerm", "1.99.6", "MIT", "terminál", read(ROOT / "vendor/swiftterm/LICENSE"), re.sub(r"^`{3,}.*\n?", "", read(ROOT / "vendor/swiftterm/THIRD_PARTY.md"), flags=re.M))
add("Rust, standardní knihovna", "", "MIT", "Vzdálená plocha (RDP)", "Copyright (c) The Rust Project Contributors", MIT)
rust()

table = "\n".join(f"| {' | '.join(row)} |" for row in overview)
output = f"""# Licence třetích stran

Co cizího je v RemoteApps pro Mac, iPhone a iPad. Soubor vyrábí `apple/licenses.py`, ručně se neupravuje.

| Součást | Verze | Licence | Použití |
|---|---|---|---|
{table}

Plná znění licencí následují.
"""
output += "".join(f"\n## {title}\n\n````text\n{text}\n````\n" for title, text in sections)
assert "\n````" not in "".join(text for _, text in sections)
(HERE / "THIRD_PARTY_LICENSES.md").write_text(output, encoding="utf-8")
print(f"{len(sections)} oddílů, {len(output.encode()) // 1024} kB")
