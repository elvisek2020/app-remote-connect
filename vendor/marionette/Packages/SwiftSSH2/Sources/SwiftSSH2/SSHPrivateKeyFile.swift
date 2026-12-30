// RemoteApps: this file is not part of Marionette. Licensed like the rest of the package.
// SPDX-License-Identifier: Apache-2.0

import CLibSSH2
public import Foundation

public enum SSHPrivateKeyFile {
    /// Reads a private key in OpenSSH or PEM format with the code that logs in with it, and returns
    /// its public half in SSH wire format. Throws ``SSHError/unusableKey(_:)`` when the passphrase is
    /// missing or wrong, or the key is of a kind the library does not know.
    ///
    /// Deriving the key from a passphrase is slow on purpose; do not call this on the main thread.
    public static func publicKey(of file: Data, passphrase: String?) throws(SSHError) -> (algorithm: String, publicKey: Data) {
        guard libssh2_init(0) == 0, let session = marionette_ssh2_session_init(nil) else {
            throw .library(code: LIBSSH2_ERROR_ALLOC, message: "libssh2 could not allocate a session")
        }
        defer { libssh2_session_free(session) }
        var algorithm: UnsafeMutablePointer<UInt8>?
        var key: UnsafeMutablePointer<UInt8>?
        var (algorithmLength, keyLength) = (0, 0)
        defer {
            // Allocated with the session's allocator, which is malloc's.
            free(algorithm)
            free(key)
        }
        let status = file.withUnsafeBytes { bytes in
            remoteapps_ssh2_public_key(
                session, bytes.bindMemory(to: CChar.self).baseAddress, bytes.count, passphrase ?? "",
                &algorithm, &algorithmLength, &key, &keyLength
            )
        }
        guard status == 0, let algorithm, let key, algorithmLength > 0, keyLength > 0 else {
            throw .unusableKey("code \(status)")
        }
        return (
            String(decoding: UnsafeBufferPointer(start: algorithm, count: algorithmLength), as: UTF8.self),
            Data(bytes: key, count: keyLength)
        )
    }
}
