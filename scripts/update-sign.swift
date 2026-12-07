#!/usr/bin/env swift
import Foundation
import CryptoKit

// Release signer for Siphon's self-updater.
//
//   swift scripts/update-sign.swift generate <private-key-file>
//   swift scripts/update-sign.swift sign <private-key-file> <version> <sha256> <url>
//
// `generate` prints the base64 Ed25519 public key to embed in Info.plist
// (`SiphonUpdatePublicKey`, or SIPHON_UPDATE_PUBLIC_KEY at build time) and
// writes the raw private key with 0600 permissions. Keep that file offline:
// anyone holding it can sign an update the app will install.
//
// `sign` prints the base64 signature for the feed's `signature` field. The
// signed payload is exactly "<version>\n<sha256>\n<url>", which binds the
// package digest to the advertised version and download address.

func fail(_ message: String) -> Never {
    FileHandle.standardError.write(Data((message + "\n").utf8))
    exit(1)
}

let args = CommandLine.arguments
guard args.count >= 3 else {
    fail("usage: update-sign.swift generate <key-file> | sign <key-file> <version> <sha256> <url>")
}

switch args[1] {
case "generate":
    let path = args[2]
    let key = Curve25519.Signing.PrivateKey()
    let url = URL(fileURLWithPath: path)
    try? FileManager.default.createDirectory(at: url.deletingLastPathComponent(),
                                             withIntermediateDirectories: true)
    do {
        try key.rawRepresentation.write(to: url, options: .atomic)
        try FileManager.default.setAttributes([.posixPermissions: 0o600],
                                              ofItemAtPath: path)
    } catch {
        fail("cannot write private key: \(error.localizedDescription)")
    }
    print(key.publicKey.rawRepresentation.base64EncodedString())
    FileHandle.standardError.write(Data("private key: \(path) (chmod 600)\n".utf8))

case "sign":
    guard args.count == 6 else {
        fail("usage: update-sign.swift sign <key-file> <version> <sha256> <url>")
    }
    let keyURL = URL(fileURLWithPath: args[2])
    guard let raw = try? Data(contentsOf: keyURL), raw.count == 32 else {
        fail("cannot read a 32-byte Ed25519 private key at \(args[2])")
    }
    guard let key = try? Curve25519.Signing.PrivateKey(rawRepresentation: raw) else {
        fail("invalid Ed25519 private key")
    }
    let payload = Data("\(args[3])\n\(args[4])\n\(args[5])".utf8)
    guard let signature = try? key.signature(for: payload) else {
        fail("signing failed")
    }
    print(signature.base64EncodedString())

default:
    fail("unknown command: \(args[1])")
}