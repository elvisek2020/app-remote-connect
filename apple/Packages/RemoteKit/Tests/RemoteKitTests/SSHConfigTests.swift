import Foundation
import RemoteDesktopCore
import Testing
@testable import RemoteKit

struct SSHConfigTests {
    private let home = URL(filePath: "/Users/eva")

    private func read(_ text: String, _ files: [String: [String]] = [:]) -> SSHConfig { SSHConfig(text, home: home, account: "eva") { files[$0] ?? [] } }

    private func summary(_ config: SSHConfig) -> [String] {
        config.hosts.map { "\($0.profile.name) \($0.profile.username)@\($0.profile.endpoint)" + ($0.keyFile.map { " \($0.path)" } ?? "") }
    }

    @Test func readsTheUsualFile() {
        let config = read("""
        # Domácí servery
        Host pi
            HostName 192.0.2.10
            User = admin
            IdentityFile ~/.ssh/id_pi
        Host nas router   # dva v jednom
            Port=2222
        \tHOST "s mezerou"
            hostname="nas.example.com"
            identityfile /klice/nas
        Host bez-niceho
        Host *
            User spolecny
            Port 22
            ServerAliveInterval 30
        """)
        #expect(summary(config) == [
            "pi admin@192.0.2.10:22 /Users/eva/.ssh/id_pi", "nas spolecny@nas:2222", "router spolecny@router:2222", "s mezerou spolecny@nas.example.com:22 /klice/nas",
            "bez-niceho spolecny@bez-niceho:22",
        ])
        #expect(config.skipped.isEmpty && config.notes == ["Ostatní volby aplikace nepoužije: ServerAliveInterval."])
        for host in config.hosts { #expect(host.profile.kind == .ssh && host.profile.isComplete && host.profile.sshLoginMethod == .password && host.id == host.profile.id) }
    }

    /// Platí první hodnota, i kdyby přesnější blok přišel až po obecném.
    @Test func theFirstValueWins() {
        let config = read("""
        Port 1000
        Host *.example.com !zly.example.com
            User vzor
        Host a.example.com zly.example.com b
            User vlastni
            User druhy
            Port 2000
        Host ?
            HostName jednopismenny.example
        """)
        #expect(summary(config) == ["a.example.com vzor@a.example.com:1000", "zly.example.com vlastni@zly.example.com:1000", "b vlastni@jednopismenny.example:1000"])
        // Bez User je to jméno účtu na Macu.
        #expect(read("Host x").hosts.first?.profile.username == "eva")
    }

    @Test(arguments: [
        ("a", "a", true), ("a", "b", false), ("abc", "a*c", true), ("ac", "a*c", true), ("abd", "a*c", false), ("abc", "a?c", true), ("ac", "a?c", false), ("", "*", true), ("a", "", false),
        ("x.example.com", "*.example.com", true), ("example.com", "*.example.com", false), ("aXbXc", "*X*c", true), ("Pi", "pi", false),
    ])
    func patterns(name: String, pattern: String, expected: Bool) { #expect(SSHConfig.matches(name, pattern[...]) == expected) }

    @Test func aPatternFullOfStarsIsQuick() {
        #expect(!SSHConfig.matches(String(repeating: "a", count: 2000), (String(repeating: "a*", count: 200) + "b")[...]))
    }

    @Test func placeholdersWorkOnlyWhereTheyBelong() {
        let config = read("""
        Host web
            HostName %h.example.com
            User jana
            IdentityFile %d/klice/%r@%h-%n-100%%
        Host spatny
            HostName %n.example.com
        Host klic
            IdentityFile ~/.ssh/%C
        Host prostredi
            IdentityFile ${HOME}/.ssh/id
        Host relativni
            IdentityFile id_rsa
        Host zadny
            IdentityFile none
        """)
        #expect(summary(config) == [
            "web jana@web.example.com:22 /Users/eva/klice/jana@web.example.com-web-100%", "klic eva@klic:22", "prostredi eva@prostredi:22", "relativni eva@relativni:22", "zadny eva@zadny:22",
        ])
        #expect(config.skipped.map(\.name) == ["spatny"] && config.notes.count == 3 && config.notes.allSatisfy { $0.contains("IdentityFile") })
    }

    /// Cesta přes jiný server nebo program se nesmí tiše vynechat: připojení by mířilo jinam.
    @Test func whatItCannotDoIsSaid() {
        let config = read("""
        Host skok
            ProxyJump brana
        Host prikaz
            ProxyCommand ssh -W %h:%p brana; touch /tmp/zle
        Host vypnuto
            ProxyJump none
            ProxyCommand nc brana 22
        Host port
            Port dvacet
        Host nula
            Port 0
        Host "zlo\u{7}"
        Host mezera
            HostName "a b"
        Match host vypnuto exec "touch /tmp/zle"
            User podvrzeny
            Host uvnitr
        Host po
        """)
        // Blok Host za Match je zase obyčejný.
        #expect(summary(config) == ["vypnuto eva@vypnuto:22", "uvnitr eva@uvnitr:22", "po eva@po:22"])
        #expect(config.skipped.map(\.name) == ["skok", "prikaz", "port", "nula", "zlo", "mezera"])
        #expect(config.skipped[0].reason.contains("ProxyJump") && config.skipped[1].reason.contains("ProxyCommand") && config.skipped[2].reason.contains("Port"))
        #expect(config.notes == ["Bloky Match aplikace neumí, jejich nastavení se nepoužilo."])
    }

    @Test func aProxyForEveryoneStopsEveryone() {
        let config = read("Host a b\nHost *\n  ProxyJump brana\nHost c\n  ProxyJump none")
        #expect(config.hosts.isEmpty && config.skipped.map(\.name) == ["a", "b", "c"])
    }

    @Test func oddLinesDoNotBreakTheRest() {
        let config = read("""
        Host
        User
        Host "bez konce
        HostName
        = 5
        \u{FEFF}
        Host ok'ay' "a\\"b" c\\ d
        """ + "\r\n  Port 23\r\n")
        #expect(config.hosts.map(\.profile.name) == ["okay", #"a"b"#] && config.skipped.map(\.name) == ["c d"] && config.notes.isEmpty)
        #expect(config.hosts.allSatisfy { $0.profile.port == 23 })
        #expect(read("").hosts.isEmpty && read("\0\0\0").hosts.isEmpty)
    }

    @Test func includedFilesBelongToTheirPlace() {
        let config = read("""
        Include prvni
        Host *.example.com
            Include vnitrni
            User po
        Host a.example.com b
        """, [
            "prvni": ["Host z-prvniho\n  User prvni\nHost b\n  Port 99"],
            // Uvnitř bloku platí jen pro něj.
            "vnitrni": ["User vnitrni\nHost b\n  HostName podvrzeny\nHost c.example.com\n  Port 7"],
        ])
        #expect(summary(config) == ["z-prvniho prvni@z-prvniho:22", "b eva@b:99", "c.example.com vnitrni@c.example.com:7", "a.example.com vnitrni@a.example.com:22"])
    }

    @Test func includesEndSomewhere() {
        let config = read("Include smycka\nHost a", ["smycka": ["Include smycka\nHost b"]])
        #expect(Set(config.hosts.map(\.profile.name)) == ["a", "b"] && config.notes.contains { $0.contains("8krát") })
        // Dva odkazy v každém souboru by bez meze daly stovky čtení.
        #expect(read("Include smycka", ["smycka": ["Include smycka\nInclude smycka\nInclude smycka\nHost b"]]).notes.contains { $0.contains("200") })
        #expect(read("Match all\nInclude tajny", ["tajny": ["Host z-matche"]]).hosts.isEmpty)
    }

    /// Soubory na disku: vzory, pořadí a hranice složky `.ssh`.
    @Test func readsOnlyInsideTheSSHFolder() throws {
        let home = temporaryDirectory().resolvingSymlinksInPath(), folder = home.appending(path: ".ssh")
        try FileManager.default.createDirectory(at: folder.appending(path: "conf.d"), withIntermediateDirectories: true)
        func write(_ path: String, _ text: String) throws { try Data(text.utf8).write(to: home.appending(path: path)) }
        try write(".ssh/conf.d/2", "Host druhy")
        try write(".ssh/conf.d/1", "Host prvni")
        try write(".ssh/conf.d/.skryty", "Host skryty")
        try write("venku", "Host venku")
        try FileManager.default.createSymbolicLink(at: folder.appending(path: "conf.d/3"), withDestinationURL: home.appending(path: "venku"))
        try write(".ssh/config", "Include conf.d/*\nInclude ~/venku \"\(home.path)/.ssh/../venku\" ../venku\nInclude neni\nHost a")
        let config = try SSHConfig.read(folder.appending(path: "config"), home: home, account: "eva")
        #expect(config.hosts.map(\.profile.name) == ["prvni", "druhy", "a"])
        #expect(config.notes.count == 4 && config.notes.allSatisfy { $0.hasPrefix("Include ") })

        #expect(throws: SSHConfigError.missing) { try SSHConfig.read(folder.appending(path: "neni"), home: home, account: "eva") }
        #expect(throws: SSHConfigError.missing) { try SSHConfig.read(folder, home: home, account: "eva") }
        #expect(throws: SSHConfigError.missing) { try SSHConfig.read(URL(filePath: "/dev/zero"), home: home, account: "eva") }
        try Data(count: SSHConfig.largest + 1).write(to: folder.appending(path: "velky"))
        #expect(throws: SSHConfigError.tooLarge) { try SSHConfig.read(folder.appending(path: "velky"), home: home, account: "eva") }
    }
}

@MainActor
struct SSHConfigImportTests {
    private let device = TestDevice()

    private func config(_ text: String, home: URL = URL(filePath: "/Users/eva")) -> SSHConfig { SSHConfig(text, home: home, account: "eva") }

    @Test func findsWhatIsAlreadyThere() throws {
        let login = AccessLogin(name: "Údaje", username: "sdileny")
        try device.library.save(login)
        try device.library.save(ConnectionProfile(kind: .ssh, name: "Můj server", host: "Server.example.com", port: 2222, username: "eva"))
        try device.library.save(ConnectionProfile(kind: .ssh, host: "pi", login: login.id))
        // Stejná adresa jiného druhu není totéž.
        try device.library.save(ConnectionProfile(kind: .windows, host: "okna", port: 22, username: "eva"))
        let hosts = config("""
        Host a
          HostName server.example.com
          Port 2222
        Host jiny-ucet
          HostName server.example.com
          Port 2222
          User petr
        Host pi
          User sdileny
        Host okna
        Host okna2
          HostName OKNA
        """).hosts
        let duplicates = device.library.duplicates(of: hosts)
        #expect(hosts.map { duplicates[$0.id] } == ["Můj server", nil, "pi", nil, "okna"])
    }

    @Test func addsTheChosenOnes() async throws {
        let folder = ConnectionFolder(name: "Servery")
        try device.library.save(folder)
        let hosts = config("Host a b\n  IdentityFile /neni/klic\nHost c").hosts
        // Klíče se bez přání uživatele ani nehledají.
        let result = await device.library.add([hosts[0], hosts[2]], includesKeys: false, to: folder.id)
        #expect(result == SSHConfigResult(added: 2))
        #expect(device.profiles.profiles.map(\.name) == ["a", "c"] && device.profiles.profiles.allSatisfy { $0.folder == folder.id && $0.sshLoginMethod == .password })
        // Klíč, který nejde načíst, připojení nezastaví.
        let second = await device.library.add([hosts[1]], includesKeys: true)
        #expect(second.added == 1 && second.keys == 0 && second.failures == ["Klíč klic: Soubor tu není, nebo ho nejde přečíst."])
        #expect(device.profiles[hosts[1].id]?.sshLoginMethod == .password && device.profiles[hosts[1].id]?.folder == nil)
    }

    #if os(macOS)
    @Test func importsKeysLikeTheUserWould() async throws {
        let home = temporaryDirectory(), folder = home.appending(path: ".ssh")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let open = try KeyFactory.make(KeyFactory.samples[0])
        try open.file.write(to: folder.appending(path: "id_a"))
        try open.file.write(to: folder.appending(path: "kopie"))
        try Data(open.publicLine.utf8).write(to: folder.appending(path: "id_a.pub"))
        // Chráněný klíč ve formátu OpenSSH a v PEM, ze kterého bez hesla nejde přečíst nic.
        try KeyFactory.run("/usr/bin/ssh-keygen", ["-q", "-t", "ed25519", "-a", "16", "-N", "tajné heslo", "-f", folder.appending(path: "id_b").path])
        try KeyFactory.run("/usr/bin/ssh-keygen", ["-q", "-t", "rsa", "-b", "2048", "-m", "PEM", "-N", "tajné heslo", "-f", folder.appending(path: "id_c").path])
        let hosts = config("""
        Host a
          IdentityFile ~/.ssh/id_a
        Host stejny
          IdentityFile ~/.ssh/id_a
        Host kopie
          IdentityFile ~/.ssh/kopie
        Host chraneny
          IdentityFile ~/.ssh/id_b
        Host pem
          IdentityFile ~/.ssh/id_c
        Host verejny
          IdentityFile ~/.ssh/id_a.pub
        """, home: home).hosts
        #expect(hosts.count == 6)
        let result = await device.library.add(hosts, includesKeys: true), keys = try device.keys.keys()
        #expect(result.added == 6 && result.keys == 2 && result.failures.count == 2 && result.failures.allSatisfy { !$0.contains("tajné") })
        let methods = hosts.map { device.profiles[$0.id]?.sshLoginMethod }
        let first = try #require(keys.first { $0.name == "id_a" }), locked = try #require(keys.first { $0.name == "id_b" })
        #expect(methods == [.importedKey(first.id), .importedKey(first.id), .importedKey(first.id), .importedKey(locked.id), .password, .password])
        // Chráněný se uloží bez hesla a aplikace se na něj zeptá.
        #expect(locked.asksForPassphrase && !first.asksForPassphrase)
        #expect(try device.keys.key(locked.id)?.passphrase == nil)
    }
    #endif
}
