import Foundation
import Testing
@testable import RemoteKit

struct SessionTabsTests {
    private let a = SessionTab.session(UUID()), b = SessionTab.session(UUID()), c = SessionTab.session(UUID())

    private func tabs(_ open: [SessionTab], active: SessionTab? = nil) -> SessionTabs {
        var tabs = SessionTabs()
        for tab in open { tabs.open(tab) }
        tabs.select(active)
        return tabs
    }

    @Test func startsWithTheOverview() {
        var tabs = SessionTabs()
        #expect(tabs.active == nil && tabs.docked.isEmpty && tabs.place(of: a) == nil)
        tabs.selectNext()
        tabs.close(a)
        tabs.detach(a)
        tabs.attach(a)
        tabs.select(a)
        #expect(tabs == SessionTabs())
    }

    @Test func newTabsGoToTheEndAndShow() {
        var tabs = tabs([a, b], active: a)
        #expect(tabs.open(c) == .tab)
        #expect(tabs.docked == [a, b, c] && tabs.active == c)
    }

    @Test func openingAgainOnlySwitches() {
        var tabs = tabs([a, b, c])
        #expect(tabs.open(a) == .tab)
        #expect(tabs.docked == [a, b, c] && tabs.active == a)
        // Volba, kam otevírat nové, už otevřené nepřesouvá.
        #expect(tabs.open(b, in: .window) == .tab)
        #expect(tabs.active == b && tabs.place(of: b) == .tab)
        tabs.detach(c)
        #expect(tabs.open(c, in: .tab) == .window)
        #expect(tabs.active == b && tabs.docked == [a, b])
    }

    @Test func aWindowDoesNotChangeTheTabs() {
        var tabs = tabs([a])
        tabs.select(nil)
        #expect(tabs.open(b, in: .window) == .window)
        #expect(tabs.docked == [a] && tabs.active == nil && tabs.place(of: b) == .window)
        tabs.select(b)
        #expect(tabs.active == nil)
        #expect(tabs.close(b) == [b])
        #expect(tabs.all == [a] && tabs.active == nil)
    }

    @Test func closingTheActiveTabShowsItsNeighbour() {
        var tabs = tabs([a, b, c], active: b)
        #expect(tabs.close(b) == [b])
        #expect(tabs.active == c)
        tabs.close(c)
        #expect(tabs.active == a)
        tabs.close(a)
        #expect(tabs.active == nil && tabs.all.isEmpty)
    }

    @Test func closingAnotherTabKeepsTheActiveOne() {
        var tabs = tabs([a, b, c], active: b)
        tabs.close(a)
        #expect(tabs.active == b && tabs.docked == [b, c])
        tabs.select(nil)
        tabs.close(b)
        #expect(tabs.active == nil && tabs.docked == [c])
        #expect(tabs.close(b).isEmpty)
    }

    @Test func aDetachedTabReturnsToTheEnd() {
        var tabs = tabs([a, b, c], active: b)
        tabs.detach(b)
        #expect(tabs.docked == [a, c] && tabs.active == c && tabs.place(of: b) == .window)
        tabs.attach(b)
        #expect(tabs.docked == [a, c, b] && tabs.active == b && tabs.detached.isEmpty)
    }

    @Test func tabsOfOneConnectionStayTogether() {
        let id = UUID(), terminal = SessionTab.session(id), files = SessionTab.files(id)
        var tabs = tabs([a, terminal, b])
        #expect(tabs.tab(of: id) == terminal)
        tabs.open(files)
        #expect(tabs.docked == [a, terminal, files, b] && tabs.active == files)
        tabs.detach(files)
        #expect(tabs.active == b)
        tabs.attach(files)
        #expect(tabs.docked == [a, terminal, files, b] && tabs.active == files)
        tabs.detach(terminal)
        #expect(tabs.tab(of: id) == terminal)
        tabs.close(terminal)
        #expect(tabs.tab(of: id) == files)
        tabs.close(files)
        #expect(tabs.tab(of: id) == nil)
    }

    @Test func neighboursInWindowsAreSkipped() {
        var tabs = tabs([a, b, c], active: a)
        tabs.detach(b)
        tabs.close(a)
        #expect(tabs.active == c)
        tabs.detach(c)
        #expect(tabs.active == nil && tabs.docked.isEmpty && tabs.all == [b, c])
    }

    @Test func switchingGoesAroundThroughTheOverview() {
        var tabs = tabs([a, b, c], active: nil)
        tabs.detach(b)
        var seen: [SessionTab?] = []
        for _ in 0..<3 {
            tabs.selectNext()
            seen.append(tabs.active)
        }
        #expect(seen == [a, c, nil])
        tabs.selectNext(forward: false)
        #expect(tabs.active == c)
        tabs.selectNext(forward: false)
        #expect(tabs.active == a)
    }

    @Test func movingChangesOnlyTheOrder() {
        var tabs = tabs([a, b, c], active: a)
        tabs.move(c, before: a)
        #expect(tabs.docked == [c, a, b] && tabs.active == a)
        tabs.move(c, before: nil)
        #expect(tabs.docked == [a, b, c])
        tabs.move(a, before: a)
        tabs.move(.session(UUID()), before: a)
        tabs.move(a, before: .session(UUID()))
        #expect(tabs.docked == [a, b, c])
        // Co má vlastní okno, v řadě není.
        tabs.detach(b)
        tabs.move(b, before: a)
        tabs.move(c, before: b)
        #expect(tabs.docked == [a, c] && tabs.detached == [b])
        tabs.move(c, before: a)
        #expect(tabs.docked == [c, a])
    }

    /// Řada se srovná, jakmile myš přejede střed sousední záložky.
    @Test func aDraggedTabGoesWhereThePointerIs() {
        let centers = [a: 50.0, b: 150, c: 250]
        for (x, expected) in [(10.0, [b, a, c]), (49, [b, a, c]), (51, [a, b, c]), (150, [a, b, c]), (249, [a, b, c]), (251, [a, c, b]), (900, [a, c, b])] {
            var tabs = tabs([a, b, c], active: a)
            tabs.drag(b, to: x, centers: centers)
            #expect(tabs.docked == expected && tabs.active == a, "\(x)")
        }
        // Záložka, o které se ještě neví, kde je, zůstane vpravo.
        var tabs = tabs([a, b, c])
        tabs.drag(a, to: 200, centers: [a: 50, b: 150])
        #expect(tabs.docked == [b, a, c])
    }

    @Test func macFilesEndWithTheirSession() {
        let id = UUID(), mac = SessionTab.session(id), files = SessionTab.macFiles(id)
        var tabs = tabs([a, mac, files, b], active: files)
        #expect(tabs.close(mac) == [mac, files])
        #expect(tabs.docked == [a, b] && tabs.active == b)
        // Samotné soubory relaci nechají.
        tabs = self.tabs([a, mac, files], active: files)
        #expect(tabs.close(files) == [files])
        #expect(tabs.docked == [a, mac] && tabs.active == mac)
        // I když je každé jinde.
        tabs.open(files, in: .window)
        #expect(tabs.close(mac) == [mac, files])
        #expect(tabs.all == [a] && tabs.place(of: files) == nil)
    }

    /// Soubory na serveru SSH mají vlastní spojení, i ty k rychlému připojení, po kterém v seznamu nic není.
    @Test func serverFilesOutliveTheirTerminal() {
        let quick = UUID()
        var tabs = tabs([a, .session(quick), .files(quick)], active: .session(quick))
        #expect(tabs.close(.session(quick)) == [.session(quick)])
        #expect(tabs.docked == [a, .files(quick)] && tabs.active == .files(quick))
        #expect(SessionTab.files(quick).connection == quick)
    }

    @Test func keepsItsIdentityWhenSaved() throws {
        for tab in [a, .files(UUID()), .macFiles(UUID())] {
            #expect(try JSONDecoder().decode(SessionTab.self, from: JSONEncoder().encode(tab)) == tab)
        }
    }
}
