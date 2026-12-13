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

private extension Data {
    func u32le(_ i: Int) -> UInt32 { withUnsafeBytes { $0.loadUnaligned(fromByteOffset: i, as: UInt32.self) }.littleEndian }
    func u32be(_ i: Int) -> UInt32 { withUnsafeBytes { $0.loadUnaligned(fromByteOffset: i, as: UInt32.self) }.bigEndian }
    func u64be(_ i: Int) -> UInt64 { withUnsafeBytes { $0.loadUnaligned(fromByteOffset: i, as: UInt64.self) }.bigEndian }
}
