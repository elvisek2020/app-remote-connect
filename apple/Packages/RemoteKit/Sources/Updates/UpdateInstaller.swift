#if os(macOS)
import Foundation

/// Výměna aplikace za ověřenou novou verzi. Nová se připraví vedle staré ještě za běhu; po ukončení je pomocný skript jen prohodí,
/// novou spustí, a když nenaskočí, vrátí starou.
public struct UpdateInstaller: Sendable {
    public static let appName = "RemoteApps.app"
    /// Spuštění po výměně: za tím je pracovní složka, do které nová verze potvrdí, že běží.
    public static let updatedArgument = "-RemoteAppsUpdated"
    /// Spuštění po návratu: za tím je verze, která se nespustila.
    public static let failedArgument = "-RemoteAppsUpdateFailed"
    private static let prefix = ".RemoteApps-update-"

    private let target: URL
    private let work: URL
    private var staged: URL { work.appending(path: "new/\(Self.appName)") }

    /// Jde tahle kopie vyměnit?
    public static func check(_ target: URL) throws(UpdateError) {
        guard !target.pathComponents.contains("AppTranslocation") else { throw .translocated }
        let parent = target.deletingLastPathComponent().path
        guard FileManager.default.isWritableFile(atPath: parent), FileManager.default.isWritableFile(atPath: target.path) else { throw .notWritable(parent) }
        guard PackageCheck.canVerify else { throw .notInstallable }
    }

    /// Zkopíruje novou verzi vedle té, kterou má nahradit, a ověří i kopii.
    public static func prepare(_ app: URL, replacing target: URL, release: ReleaseVersion, current: ReleaseVersion) async throws -> UpdateInstaller {
        let target = target.resolvingSymlinksInPath(), parent = target.deletingLastPathComponent()
        // Zbytky po výměně, kterou přerušilo třeba vypnutí Macu.
        for name in (try? FileManager.default.contentsOfDirectory(atPath: parent.path)) ?? [] where name.hasPrefix(prefix) {
            try? FileManager.default.removeItem(at: parent.appending(path: name))
        }
        let installer = UpdateInstaller(target: target, work: parent.appending(path: prefix + UUID().uuidString, directoryHint: .isDirectory))
        do {
            try FileManager.default.createDirectory(at: installer.staged.deletingLastPathComponent(), withIntermediateDirectories: true)
            try await run("/usr/bin/ditto", app.path, installer.staged.path)
            try PackageCheck.check(installer.staged, release: release, current: current)
        } catch {
            installer.discard()
            throw error
        }
        return installer
    }

    public func discard() { try? FileManager.default.removeItem(at: work) }

    /// Spustí skript, který počká na konec aplikace. Když se do minuty neukončí, uklidí po sobě a nic nezmění.
    public func start(version: ReleaseVersion) throws -> Process {
        let process = Process()
        process.executableURL = URL(filePath: "/bin/sh")
        process.arguments = ["-c", Self.script, "remoteapps-update", String(ProcessInfo.processInfo.processIdentifier), target.path, work.path, version.description]
        process.standardInput = FileHandle.nullDevice
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        try process.run()
        return process
    }

    /// Nová verze potvrdí skriptu, že naskočila.
    /// - Parameter work: Údaj z příkazové řádky, proto smí ukazovat jen na pracovní složku vedle aplikace.
    public static func confirmStart(of app: URL, work: String) {
        let folder = URL(filePath: work, directoryHint: .isDirectory).standardizedFileURL
        guard folder.lastPathComponent.hasPrefix(prefix), folder.deletingLastPathComponent().path == app.resolvingSymlinksInPath().deletingLastPathComponent().path,
              FileManager.default.fileExists(atPath: folder.path) else { return }
        try? Data().write(to: folder.appending(path: "started"))
    }

    static let script = """
    PID=$1 TARGET=$2 WORK=$3 VERSION=$4
    NEW="$WORK/new/RemoteApps.app" OLD="$WORK/old/RemoteApps.app"
    LSREGISTER=/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister

    # Bez UTF-8 by ps vypsal písmena s diakritikou jinak, než jsou v cestě.
    is_running() { LC_ALL=en_US.UTF-8 ps -axww -o comm= | PROGRAMS="$TARGET/Contents/MacOS/" awk 'index($0, ENVIRON["PROGRAMS"]) == 1 { found = 1 } END { exit !found }'; }

    # Konec 0, když nová verze ohlásila start nebo aspoň dvě minuty běží. Na objevení má $1 půlvteřin.
    has_started() {
        seen=0 i=0
        while [ "$i" -lt 240 ]; do
            [ -e "$WORK/started" ] && return 0
            if is_running; then seen=1; elif [ "$seen" = 1 ] || [ "$i" -ge "$1" ]; then sleep 0.5; [ -e "$WORK/started" ]; return; fi
            i=$((i + 1))
            sleep 0.5
        done
        return 0
    }

    i=0
    while kill -0 "$PID" 2>/dev/null; do
        i=$((i + 1))
        [ "$i" -gt 600 ] && { rm -rf "$WORK"; exit 1; }
        sleep 0.1
    done

    mkdir "$WORK/old" && mv "$TARGET" "$OLD" || { rm -rf "$WORK"; open -n "$TARGET" --args \(failedArgument) "$VERSION"; exit 1; }
    if mv "$NEW" "$TARGET"; then
        # Dock a Finder si podle času obnoví ikonu a údaje.
        touch "$TARGET"
        "$LSREGISTER" -f "$TARGET"
        if open -n "$TARGET" --args \(updatedArgument) "$WORK"; then wait=40; else wait=4; fi
        has_started "$wait" && { rm -rf "$WORK"; exit 0; }
    fi
    rm -rf "$TARGET"
    if mv "$OLD" "$TARGET"; then
        "$LSREGISTER" -f "$TARGET"
        open -n "$TARGET" --args \(failedArgument) "$VERSION"
        rm -rf "$WORK"
    fi
    exit 1
    """
}
#endif
