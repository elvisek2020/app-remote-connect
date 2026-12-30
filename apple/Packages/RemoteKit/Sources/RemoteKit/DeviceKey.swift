import CryptoKit
import Foundation
import RemoteDesktopTransport
import Security

/// SSH klíč Ed25519 tohoto zařízení. Vznikne tady a neopouští Klíčenku; na servery se kopíruje jen
/// veřejná část.
public struct DeviceKey: Sendable {
    private let key: Curve25519.Signing.PrivateKey

    init(key: Curve25519.Signing.PrivateKey = .init()) { self.key = key }

    init(rawRepresentation: Data) throws { key = try .init(rawRepresentation: rawRepresentation) }

    var rawRepresentation: Data { key.rawRepresentation }

    /// Veřejný klíč ve tvaru, jaký používá SSH.
    var publicKey: Data {
        var data = Data()
        for field in [Data("ssh-ed25519".utf8), key.publicKey.rawRepresentation] {
            withUnsafeBytes(of: UInt32(field.count).bigEndian) { data.append(contentsOf: $0) }
            data.append(field)
        }
        return data
    }

    /// Řádek do souboru `~/.ssh/authorized_keys`.
    public func authorizedKeysLine(comment: String) -> String {
        let comment = comment.filter { $0.isLetter || $0.isNumber || "-_.@".contains($0) }
        return "ssh-ed25519 \(publicKey.base64EncodedString()) \(comment.isEmpty ? "RemoteApps" : comment)"
    }

    public var signer: SSHKeySigner {
        SSHKeySigner(publicKey: publicKey) { [key] in try? key.signature(for: $0) }
    }
}

public protocol DeviceKeyStore: Sendable {
    /// Klíč zařízení; poprvé ho vytvoří.
    func key() throws -> DeviceKey
}

public struct KeychainDeviceKeyStore: DeviceKeyStore {
    private let service: String

    public init(service: String = "cz.elvisek.remoteapps.devicekey") { self.service = service }

    private var query: [CFString: Any] {
        [kSecClass: kSecClassGenericPassword, kSecAttrService: service, kSecAttrAccount: "ed25519"]
    }

    public func key() throws -> DeviceKey {
        if let key = try load() { return key }
        let key = DeviceKey()
        var item = query
        item[kSecValueData] = key.rawRepresentation
        item[kSecAttrLabel] = "RemoteApps SSH"
        #if !os(macOS)
        item[kSecAttrAccessible] = kSecAttrAccessibleWhenUnlockedThisDeviceOnly
        #endif
        switch SecItemAdd(item as CFDictionary, nil) {
        case errSecSuccess: return key
        case errSecDuplicateItem:
            // Mezitím ho vytvořilo jiné okno.
            if let key = try load() { return key }
            throw KeychainError(status: errSecDuplicateItem)
        case let status: throw KeychainError(status: status)
        }
    }

    private func load() throws -> DeviceKey? {
        var query = query
        query[kSecReturnData] = true
        query[kSecMatchLimit] = kSecMatchLimitOne
        var result: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &result)
        if status == errSecItemNotFound { return nil }
        guard status == errSecSuccess, let data = result as? Data else { throw KeychainError(status: status) }
        return try DeviceKey(rawRepresentation: data)
    }
}

/// Jen v paměti; pro testy.
public struct InMemoryDeviceKeyStore: DeviceKeyStore {
    private let stored = DeviceKey()
    public init() {}
    public func key() -> DeviceKey { stored }
}
