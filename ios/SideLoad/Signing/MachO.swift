import Foundation

/// Spots App Store encryption (FairPlay) in an app's executable: such an .ipa can be re-signed, but iOS
/// then refuses it with "A valid provisioning profile for this executable was not found".
enum MachO {
    static func isEncrypted(_ url: URL) -> Bool {
        guard let fh = try? FileHandle(forReadingFrom: url) else { return false }
        defer { try? fh.close() }
        func read(_ offset: UInt64, _ count: Int) -> Data? {
            guard (try? fh.seek(toOffset: offset)) != nil, let d = try? fh.read(upToCount: count), d.count == count else { return nil }
            return d
        }
        func slice(_ base: UInt64) -> Bool {
            guard let h = read(base, 28) else { return false }
            let magic = h.u32le(0)
            guard magic == 0xFEEDFACF || magic == 0xFEEDFACE else { return false }
            let headerSize: UInt64 = magic == 0xFEEDFACF ? 32 : 28
            let ncmds = Int(h.u32le(16)), size = Int(h.u32le(20))
            guard size > 0, size < 8_000_000, let cmds = read(base + headerSize, size) else { return false }
            var p = 0
            for _ in 0..<ncmds {
                guard p + 8 <= cmds.count else { break }
                let cmd = cmds.u32le(p), cmdSize = Int(cmds.u32le(p + 4))
                // LC_ENCRYPTION_INFO(_64): cryptid at +16
                if (cmd == 0x21 || cmd == 0x2C), p + 20 <= cmds.count, cmds.u32le(p + 16) != 0 { return true }
                guard cmdSize > 0 else { break }
                p += cmdSize
            }
            return false
        }
        guard let head = read(0, 8) else { return false }
        let fat = head.u32be(0)
        if fat == 0xCAFEBABE || fat == 0xCAFEBABF {
            let n = Int(head.u32be(4)), is64 = fat == 0xCAFEBABF, entry = is64 ? 32 : 20
            guard n > 0, n < 32, let archs = read(8, n * entry) else { return false }
            for i in 0..<n {
                let off = is64 ? archs.u64be(i * entry + 8) : UInt64(archs.u32be(i * entry + 8))
                if slice(off) { return true }
            }
            return false
        }
        return slice(0)
    }
}

extension MachO {
    struct Signature {
        var slices = 0                       // slices with a code signature
        var appIds: [String] = []            // application-identifier per slice
        var certMatches = 0                  // slices whose CMS signature contains the given certificate
        var extraEntitlements: Set<String> = []
    }

    /// Reads LC_CODE_SIGNATURE of every slice: entitlements blob (0xfade7171) and CMS blob (0xfade0b01).
    static func signature(_ url: URL, cert: Data?) -> Signature {
        var out = Signature()
        guard let all = try? Data(contentsOf: url, options: .alwaysMapped), all.count >= 8 else { return out }
        func slice(_ base: Int) {
            guard base + 28 <= all.count else { return }
            let magic = all.u32le(base)
            guard magic == 0xFEEDFACF || magic == 0xFEEDFACE else { return }
            let hdr = magic == 0xFEEDFACF ? 32 : 28
            let ncmds = Int(all.u32le(base + 16))
            var p = base + hdr
            for _ in 0..<ncmds {
                guard p + 16 <= all.count else { return }
                let cmd = all.u32le(p), size = Int(all.u32le(p + 4))
                if cmd == 0x1D {                                   // LC_CODE_SIGNATURE
                    let off = base + Int(all.u32le(p + 8)), len = Int(all.u32le(p + 12))
                    guard off + 12 <= all.count, off + len <= all.count, all.u32be(off) == 0xFADE0CC0 else { return }
                    out.slices += 1
                    let count = Int(all.u32be(off + 8))
                    for i in 0..<count {
                        let e = off + 12 + i * 8
                        guard e + 8 <= all.count else { break }
                        let blob = off + Int(all.u32be(e + 4))
                        guard blob + 8 <= all.count else { continue }
                        let bmagic = all.u32be(blob), blen = Int(all.u32be(blob + 4))
                        guard blen >= 8, blob + blen <= all.count else { continue }
                        let body = all.subdata(in: (blob + 8)..<(blob + blen))
                        if bmagic == 0xFADE7171,
                           let ent = (try? PropertyListSerialization.propertyList(from: body, format: nil)) as? [String: Any] {
                            if let id = ent["application-identifier"] as? String { out.appIds.append(id) }
                            out.extraEntitlements.formUnion(ent.keys)
                        }
                        if bmagic == 0xFADE0B01, let cert, body.range(of: cert) != nil { out.certMatches += 1 }
                    }
                    return
                }
                guard size > 0 else { return }
                p += size
            }
        }
        let fat = all.u32be(0)
        if fat == 0xCAFEBABE || fat == 0xCAFEBABF {
            let n = Int(all.u32be(4)), is64 = fat == 0xCAFEBABF, entry = is64 ? 32 : 20
            for i in 0..<min(n, 32) {
                let e = 8 + i * entry
                guard e + entry <= all.count else { break }
                slice(is64 ? Int(all.u64be(e + 8)) : Int(all.u32be(e + 8)))
            }
        } else {
            slice(0)
        }
        return out
    }
}

private extension Data {
    func u32le(_ i: Int) -> UInt32 { withUnsafeBytes { $0.loadUnaligned(fromByteOffset: i, as: UInt32.self) }.littleEndian }
    func u32be(_ i: Int) -> UInt32 { withUnsafeBytes { $0.loadUnaligned(fromByteOffset: i, as: UInt32.self) }.bigEndian }
    func u64be(_ i: Int) -> UInt64 { withUnsafeBytes { $0.loadUnaligned(fromByteOffset: i, as: UInt64.self) }.bigEndian }
}
