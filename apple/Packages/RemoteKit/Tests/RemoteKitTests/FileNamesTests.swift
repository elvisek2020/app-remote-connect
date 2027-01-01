import Foundation
import Testing
@testable import RemoteKit

/// Jméno od serveru nesmí vést jinam ani nic předstírat.
struct FileNamesTests {
    @Test(arguments: ["", ".", "..", "a/b", "/", "../x", "a\0b", "/\u{301}x"]) func namesThatLeadElsewhereAreRefused(_ name: String) {
        #expect(!FileNames.isSingle(name))
        #expect(FileNames.local(name) == nil)
        #expect(FileNames.problem(name) != nil)
    }

    @Test(arguments: ["zpráva.txt", ".bashrc", "...", "a b", "👨‍👩‍👧.png", "a:b"]) func ordinaryNamesStayAsTheyAre(_ name: String) {
        #expect(FileNames.local(name) == name)
        #expect(FileNames.shown(name) == name)
        #expect(FileNames.problem(name) == nil)
    }

    @Test func aBackslashCannotBeDownloadedButCanBeShown() {
        #expect(FileNames.local("..\\x") == nil)
        #expect(FileNames.shown("..\\x") == "..\\x")
    }

    @Test(arguments: ["\u{202E}", "\u{2066}", "\u{200F}", "\n", "\u{7}", "\u{2028}"]) func deceptiveCharactersAreReplaced(_ character: String) {
        let name = "faktura" + character + "gpj.exe"
        #expect(FileNames.shown(name) == "faktura\u{FFFD}gpj.exe")
        #expect(FileNames.local(name) == "faktura_gpj.exe")
        #expect(FileNames.problem(name) != nil)
    }

    @Test func numberedNamesKeepTheExtensionAndFit() {
        #expect(FileNames.numbered("zpráva.txt", 2) == "zpráva 2.txt")
        #expect(FileNames.numbered("README", 3) == "README 3")
        #expect(FileNames.numbered(".bashrc", 2) == ".bashrc 2")
        #expect(FileNames.numbered("a.tar.gz", 2) == "a.tar 2.gz")
        let long = FileNames.numbered(String(repeating: "ž", count: 125) + ".txt", 12)
        #expect(long.utf8.count <= FileNames.longest && long.hasSuffix("ž 12.txt"))
        #expect(FileNames.problem(String(repeating: "ž", count: 128)) != nil)
    }

    @Test func temporaryNamesAreHiddenAndUnique() {
        let names = (0..<100).map { _ in FileNames.temporary() }
        #expect(Set(names).count == 100 && names.allSatisfy { $0.hasPrefix(".remoteapps-") && FileNames.isSingle($0) })
    }

    @Test func paths() {
        #expect(RemotePath.joined("/", "a") == "/a" && RemotePath.joined("/a", "b") == "/a/b" && RemotePath.joined("/a/", "b") == "/a/b")
        #expect(RemotePath.parent("/") == nil && RemotePath.parent("/a") == "/" && RemotePath.parent("/a/b") == "/a" && RemotePath.parent("/a/b/") == "/a")
        #expect(RemotePath.name("/") == "/" && RemotePath.name("/a") == "a" && RemotePath.name("/a/b b") == "b b" && RemotePath.name("/a/b/") == "b")
        #expect(RemotePath.ancestors("/home/jana") == ["/home/jana", "/home", "/"])
        // Diakritika hned za lomítkem z něj ve Swiftu udělá jiný znak.
        #expect(RemotePath.parent("/a/\u{301}b") == "/a" && RemotePath.name("/a/\u{301}b") == "\u{301}b")
        #expect(RemotePath.parent("/C:/Users") == "/C:")
    }
}
