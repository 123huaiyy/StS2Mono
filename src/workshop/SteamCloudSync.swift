import Foundation
import CommonCrypto
import Security
import SwiftUI
import zlib

// MARK: - Protobuf Helpers (Proto2 Explicit Presence)

private extension ProtobufEncoder {
    mutating func writeBoolAlways(fieldNumber: UInt32, value: Bool) {
        writeTag(fieldNumber: fieldNumber, wireType: .varint)
        writeVarint(value ? 1 : 0)
    }

    mutating func writeUInt32Always(fieldNumber: UInt32, value: UInt32) {
        writeTag(fieldNumber: fieldNumber, wireType: .varint)
        writeVarint(UInt64(value))
    }

    mutating func writeUInt64Always(fieldNumber: UInt32, value: UInt64) {
        writeTag(fieldNumber: fieldNumber, wireType: .varint)
        writeVarint(value)
    }
}

// MARK: - Steam Cloud Protobuf Messages (Valve steammessages_cloud.proto)

private struct SteamCloudHTTPHeader: Equatable, Sendable {
    var name: String = ""
    var value: String = ""

    static func deserialize(from data: Data) throws -> Self {
        var decoder = ProtobufDecoder(data)
        var msg = Self()
        while let tag = try decoder.readTag() {
            switch tag.fieldNumber {
            case 1: msg.name = try decoder.readString()
            case 2: msg.value = try decoder.readString()
            default: try decoder.skip(wireType: tag.wireType)
            }
        }
        return msg
    }
}

private struct CCloud_GetAppFileChangelist_Request {
    var appID: UInt32
    var syncedChangeNumber: UInt64 = 0

    func serialize() -> Data {
        var enc = ProtobufEncoder()
        enc.writeUInt32(fieldNumber: 1, value: appID)
        enc.writeUInt64Always(fieldNumber: 2, value: syncedChangeNumber)
        return enc.data
    }
}

private struct CCloud_AppFileInfo: Sendable {
    var fileName: String = ""
    var shaFile: Data = Data()
    var timeStamp: UInt64 = 0
    var rawFileSize: UInt32 = 0
    /// ECloudStoragePersistState: 0 = Persisted, 1 = Forgotten, 2 = Deleted
    var persistState: Int32 = 0
    var platformsToSync: UInt32 = 0xFFFFFFFF
    var pathPrefixIndex: UInt32? = nil
    var machineNameIndex: UInt32? = nil
    var reuploadRequested: Bool = false

    static func deserialize(from data: Data) throws -> Self {
        var decoder = ProtobufDecoder(data)
        var msg = Self()
        while let tag = try decoder.readTag() {
            switch tag.fieldNumber {
            case 1: msg.fileName = try decoder.readString()
            case 2: msg.shaFile = try decoder.readBytes()
            case 3: msg.timeStamp = try decoder.readVarint()
            case 4: msg.rawFileSize = UInt32(truncatingIfNeeded: try decoder.readVarint())
            case 5: msg.persistState = Int32(truncatingIfNeeded: try decoder.readVarint())
            case 6: msg.platformsToSync = UInt32(truncatingIfNeeded: try decoder.readVarint())
            case 7: msg.pathPrefixIndex = UInt32(truncatingIfNeeded: try decoder.readVarint())
            case 8: msg.machineNameIndex = UInt32(truncatingIfNeeded: try decoder.readVarint())
            case 9: msg.reuploadRequested = (try decoder.readVarint()) != 0
            default: try decoder.skip(wireType: tag.wireType)
            }
        }
        return msg
    }
}

private struct CCloud_GetAppFileChangelist_Response: Sendable {
    var currentChangeNumber: UInt64 = 0
    var files: [CCloud_AppFileInfo] = []
    var isOnlyDelta: Bool = false
    var pathPrefixes: [String] = []
    var machineNames: [String] = []
    var appBuildIDHWM: UInt64 = 0

    static func deserialize(from data: Data) throws -> Self {
        var decoder = ProtobufDecoder(data)
        var msg = Self()
        while let tag = try decoder.readTag() {
            switch tag.fieldNumber {
            case 1: msg.currentChangeNumber = try decoder.readVarint()
            case 2: msg.files.append(try CCloud_AppFileInfo.deserialize(from: try decoder.readBytes()))
            case 3: msg.isOnlyDelta = (try decoder.readVarint()) != 0
            case 4: msg.pathPrefixes.append(try decoder.readString())
            case 5: msg.machineNames.append(try decoder.readString())
            case 6: msg.appBuildIDHWM = try decoder.readVarint()
            default: try decoder.skip(wireType: tag.wireType)
            }
        }
        return msg
    }
}

private struct CCloud_ClientGetAppQuotaUsage_Request {
    var appID: UInt32

    func serialize() -> Data {
        var enc = ProtobufEncoder()
        enc.writeUInt32(fieldNumber: 1, value: appID)
        return enc.data
    }
}

struct CloudQuotaInfo: Equatable, Sendable {
    var existingFiles: UInt32 = 0
    var existingBytes: UInt64 = 0
    var maxNumFiles: UInt32 = 0
    var maxNumBytes: UInt64 = 0

    static func deserialize(from data: Data) throws -> Self {
        var decoder = ProtobufDecoder(data)
        var msg = Self()
        while let tag = try decoder.readTag() {
            switch tag.fieldNumber {
            case 1: msg.existingFiles = UInt32(truncatingIfNeeded: try decoder.readVarint())
            case 2: msg.existingBytes = try decoder.readVarint()
            case 3: msg.maxNumFiles = UInt32(truncatingIfNeeded: try decoder.readVarint())
            case 4: msg.maxNumBytes = try decoder.readVarint()
            default: try decoder.skip(wireType: tag.wireType)
            }
        }
        return msg
    }
}

private struct CCloud_GetClientEncryptionKey_Response: Sendable {
    var key: Data = Data()
    var crc: Int32 = 0

    static func deserialize(from data: Data) throws -> Self {
        var decoder = ProtobufDecoder(data)
        var msg = Self()
        while let tag = try decoder.readTag() {
            switch tag.fieldNumber {
            case 1: msg.key = try decoder.readBytes()
            case 2: msg.crc = Int32(truncatingIfNeeded: try decoder.readVarint())
            default: try decoder.skip(wireType: tag.wireType)
            }
        }
        return msg
    }
}

private struct CCloud_ClientFileDownload_Request {
    var appID: UInt32
    var filename: String
    var realm: UInt32 = 1 // k_ESteamRealmGlobal
    var forceProxy: Bool = false

    func serialize() -> Data {
        var enc = ProtobufEncoder()
        enc.writeUInt32(fieldNumber: 1, value: appID)
        enc.writeString(fieldNumber: 2, value: filename)
        if realm != 0 {
            enc.writeUInt32(fieldNumber: 3, value: realm)
        }
        enc.writeBool(fieldNumber: 4, value: forceProxy)
        return enc.data
    }
}

private struct CCloud_ClientFileDownload_Response: Sendable {
    var appID: UInt32 = 0
    var fileSize: UInt32 = 0
    var rawFileSize: UInt32 = 0
    var shaFile: Data = Data()
    var timeStamp: UInt64 = 0
    var isExplicitDelete: Bool = false
    var urlHost: String = ""
    var urlPath: String = ""
    var useHTTPS: Bool = true
    var requestHeaders: [SteamCloudHTTPHeader] = []
    var encrypted: Bool = false

    static func deserialize(from data: Data) throws -> Self {
        var decoder = ProtobufDecoder(data)
        var msg = Self()
        while let tag = try decoder.readTag() {
            switch tag.fieldNumber {
            case 1: msg.appID = UInt32(truncatingIfNeeded: try decoder.readVarint())
            case 2: msg.fileSize = UInt32(truncatingIfNeeded: try decoder.readVarint())
            case 3: msg.rawFileSize = UInt32(truncatingIfNeeded: try decoder.readVarint())
            case 4: msg.shaFile = try decoder.readBytes()
            case 5: msg.timeStamp = try decoder.readVarint()
            case 6: msg.isExplicitDelete = (try decoder.readVarint()) != 0
            case 7: msg.urlHost = try decoder.readString()
            case 8: msg.urlPath = try decoder.readString()
            case 9: msg.useHTTPS = (try decoder.readVarint()) != 0
            case 10: msg.requestHeaders.append(try SteamCloudHTTPHeader.deserialize(from: try decoder.readBytes()))
            case 11: msg.encrypted = (try decoder.readVarint()) != 0
            default: try decoder.skip(wireType: tag.wireType)
            }
        }
        return msg
    }
}

private struct CCloud_BeginAppUploadBatch_Request {
    var appID: UInt32
    var machineName: String
    var filesToUpload: [String]
    var filesToDelete: [String] = []
    var clientID: UInt64 = 0
    var appBuildID: UInt64 = 0

    func serialize() -> Data {
        var enc = ProtobufEncoder()
        enc.writeUInt32(fieldNumber: 1, value: appID)
        enc.writeString(fieldNumber: 2, value: machineName)
        for path in filesToUpload {
            enc.writeString(fieldNumber: 3, value: path)
        }
        for path in filesToDelete {
            enc.writeString(fieldNumber: 4, value: path)
        }
        enc.writeUInt64(fieldNumber: 5, value: clientID)
        enc.writeUInt64(fieldNumber: 6, value: appBuildID)
        return enc.data
    }
}

private struct CCloud_BeginAppUploadBatch_Response: Sendable {
    var batchID: UInt64 = 0
    var appChangeNumber: UInt64 = 0

    static func deserialize(from data: Data) throws -> Self {
        var decoder = ProtobufDecoder(data)
        var msg = Self()
        while let tag = try decoder.readTag() {
            switch tag.fieldNumber {
            case 1: msg.batchID = try decoder.readVarint()
            case 4: msg.appChangeNumber = try decoder.readVarint()
            default: try decoder.skip(wireType: tag.wireType)
            }
        }
        return msg
    }
}

private struct CCloud_ClientBeginFileUpload_Request {
    var appID: UInt32
    var fileSize: UInt32
    var rawFileSize: UInt32
    var fileSha: Data
    var timeStamp: UInt64
    var filename: String
    var platformsToSync: UInt32 = 0xFFFFFFFF
    var cellID: UInt32 = 0
    var canEncrypt: Bool = false
    var isSharedFile: Bool = false
    var uploadBatchID: UInt64

    func serialize() -> Data {
        var enc = ProtobufEncoder()
        enc.writeUInt32(fieldNumber: 1, value: appID)
        enc.writeUInt32Always(fieldNumber: 2, value: fileSize)
        enc.writeUInt32Always(fieldNumber: 3, value: rawFileSize)
        enc.writeBytes(fieldNumber: 4, value: fileSha)
        enc.writeUInt64(fieldNumber: 5, value: timeStamp)
        enc.writeString(fieldNumber: 6, value: filename)
        enc.writeUInt32(fieldNumber: 7, value: platformsToSync)
        enc.writeUInt32(fieldNumber: 9, value: cellID)
        enc.writeBoolAlways(fieldNumber: 10, value: canEncrypt)
        enc.writeBool(fieldNumber: 11, value: isSharedFile)
        enc.writeUInt64(fieldNumber: 13, value: uploadBatchID)
        return enc.data
    }
}

private struct ClientCloudFileUploadBlockDetails: Sendable {
    var urlHost: String = ""
    var urlPath: String = ""
    var useHTTPS: Bool = true
    /// EHTTPMethod: 1=GET, 2=HEAD, 3=POST, 4=PUT, 5=DELETE, 6=OPTIONS, 7=PATCH
    var httpMethod: Int32 = 4
    var requestHeaders: [SteamCloudHTTPHeader] = []
    var blockOffset: UInt64 = 0
    var blockLength: UInt32 = 0
    var explicitBodyData: Data = Data()
    var mayParallelize: Bool = false

    var httpMethodString: String {
        switch httpMethod {
        case 1: return "GET"
        case 2: return "HEAD"
        case 3: return "POST"
        case 4: return "PUT"
        case 5: return "DELETE"
        case 6: return "OPTIONS"
        case 7: return "PATCH"
        default: return "PUT"
        }
    }

    static func deserialize(from data: Data) throws -> Self {
        var decoder = ProtobufDecoder(data)
        var msg = Self()
        while let tag = try decoder.readTag() {
            switch tag.fieldNumber {
            case 1: msg.urlHost = try decoder.readString()
            case 2: msg.urlPath = try decoder.readString()
            case 3: msg.useHTTPS = (try decoder.readVarint()) != 0
            case 4: msg.httpMethod = Int32(truncatingIfNeeded: try decoder.readVarint())
            case 5: msg.requestHeaders.append(try SteamCloudHTTPHeader.deserialize(from: try decoder.readBytes()))
            case 6: msg.blockOffset = try decoder.readVarint()
            case 7: msg.blockLength = UInt32(truncatingIfNeeded: try decoder.readVarint())
            case 8: msg.explicitBodyData = try decoder.readBytes()
            case 9: msg.mayParallelize = (try decoder.readVarint()) != 0
            default: try decoder.skip(wireType: tag.wireType)
            }
        }
        return msg
    }
}

private struct CCloud_ClientBeginFileUpload_Response: Sendable {
    var encryptFile: Bool = false
    var blockRequests: [ClientCloudFileUploadBlockDetails] = []

    static func deserialize(from data: Data) throws -> Self {
        var decoder = ProtobufDecoder(data)
        var msg = Self()
        while let tag = try decoder.readTag() {
            switch tag.fieldNumber {
            case 1: msg.encryptFile = (try decoder.readVarint()) != 0
            case 2: msg.blockRequests.append(try ClientCloudFileUploadBlockDetails.deserialize(from: try decoder.readBytes()))
            default: try decoder.skip(wireType: tag.wireType)
            }
        }
        return msg
    }
}

private struct CCloud_ClientCommitFileUpload_Request {
    var transferSucceeded: Bool
    var appID: UInt32
    var fileSha: Data
    var filename: String

    func serialize() -> Data {
        var enc = ProtobufEncoder()
        enc.writeBoolAlways(fieldNumber: 1, value: transferSucceeded)
        enc.writeUInt32(fieldNumber: 2, value: appID)
        enc.writeBytes(fieldNumber: 3, value: fileSha)
        enc.writeString(fieldNumber: 4, value: filename)
        return enc.data
    }
}

private struct CCloud_ClientCommitFileUpload_Response: Sendable {
    var fileCommitted: Bool = false

    static func deserialize(from data: Data) throws -> Self {
        var decoder = ProtobufDecoder(data)
        var msg = Self()
        while let tag = try decoder.readTag() {
            switch tag.fieldNumber {
            case 1: msg.fileCommitted = (try decoder.readVarint()) != 0
            default: try decoder.skip(wireType: tag.wireType)
            }
        }
        return msg
    }
}

private struct CCloud_CompleteAppUploadBatch_Request {
    var appID: UInt32
    var batchID: UInt64
    var batchEResult: UInt32

    func serialize() -> Data {
        var enc = ProtobufEncoder()
        enc.writeUInt32(fieldNumber: 1, value: appID)
        enc.writeUInt64(fieldNumber: 2, value: batchID)
        enc.writeUInt32Always(fieldNumber: 3, value: batchEResult)
        return enc.data
    }
}

// MARK: - Crypto, Integrity & Decompression

private enum SteamCloudCrypto {
    static let maxSaveFileBytes = 32 * 1024 * 1024 // 32 MiB sanity cap for a single STS2 save file

    nonisolated static func sha1(_ data: Data) -> Data {
        var digest = [UInt8](repeating: 0, count: Int(CC_SHA1_DIGEST_LENGTH))
        if data.isEmpty {
            var dummy: UInt8 = 0
            _ = CC_SHA1(&dummy, 0, &digest)
            return Data(digest)
        }
        data.withUnsafeBytes { raw in
            _ = CC_SHA1(raw.baseAddress, CC_LONG(raw.count), &digest)
        }
        return Data(digest)
    }

    nonisolated static func sha1Hex(_ data: Data) -> String {
        data.map { String(format: "%02x", $0) }.joined()
    }

    /// Valve Steam symmetric encryption:
    /// [16-byte IV encrypted with AES-256-ECB (no padding)] + [plaintext encrypted with AES-256-CBC (PKCS7 padding)].
    nonisolated static func encryptSymmetric(plaintext: Data, key: Data) throws -> Data {
        guard key.count == 32 else {
            throw StS2Workshop.Failure("Steam 云存档加密密钥长度异常（\(key.count) 字节）。")
        }

        var iv = Data(count: 16)
        let rndStatus = iv.withUnsafeMutableBytes { buf in
            SecRandomCopyBytes(kSecRandomDefault, 16, buf.baseAddress!)
        }
        guard rndStatus == errSecSuccess else {
            throw StS2Workshop.Failure("无法生成安全随机 IV（状态码 \(rndStatus)）。")
        }

        var encryptedIV = Data(count: 16)
        var ivOutLen = 0
        let ivStatus = key.withUnsafeBytes { keyPtr in
            iv.withUnsafeBytes { inPtr in
                encryptedIV.withUnsafeMutableBytes { outPtr in
                    CCCrypt(
                        CCOperation(kCCEncrypt),
                        CCAlgorithm(kCCAlgorithmAES),
                        CCOptions(kCCOptionECBMode),
                        keyPtr.baseAddress!, key.count,
                        nil,
                        inPtr.baseAddress!, 16,
                        outPtr.baseAddress!, 16,
                        &ivOutLen
                    )
                }
            }
        }
        guard ivStatus == kCCSuccess, ivOutLen == 16 else {
            throw StS2Workshop.Failure("云存档 IV 加密失败（状态码 \(ivStatus)）。")
        }

        let bodyCap = plaintext.count + kCCBlockSizeAES128
        var encryptedBody = Data(count: bodyCap)
        var bodyOutLen = 0
        var emptyByte: UInt8 = 0
        let bodyStatus: CCCryptorStatus = key.withUnsafeBytes { keyPtr in
            iv.withUnsafeBytes { ivPtr in
                encryptedBody.withUnsafeMutableBytes { outPtr in
                    if plaintext.isEmpty {
                        return CCCrypt(
                            CCOperation(kCCEncrypt),
                            CCAlgorithm(kCCAlgorithmAES),
                            CCOptions(kCCOptionPKCS7Padding),
                            keyPtr.baseAddress!, key.count,
                            ivPtr.baseAddress!,
                            &emptyByte, 0,
                            outPtr.baseAddress!, bodyCap,
                            &bodyOutLen
                        )
                    }
                    return plaintext.withUnsafeBytes { plainPtr in
                        CCCrypt(
                            CCOperation(kCCEncrypt),
                            CCAlgorithm(kCCAlgorithmAES),
                            CCOptions(kCCOptionPKCS7Padding),
                            keyPtr.baseAddress!, key.count,
                            ivPtr.baseAddress!,
                            plainPtr.baseAddress!, plaintext.count,
                            outPtr.baseAddress!, bodyCap,
                            &bodyOutLen
                        )
                    }
                }
            }
        }
        guard bodyStatus == kCCSuccess else {
            throw StS2Workshop.Failure("云存档内容加密失败（状态码 \(bodyStatus)）。")
        }
        encryptedBody.count = bodyOutLen

        var out = Data(capacity: 16 + bodyOutLen)
        out.append(encryptedIV)
        out.append(encryptedBody)
        return out
    }

    nonisolated static func decodeDownloadedFile(
        wireData: Data,
        encrypted: Bool,
        expectedRawSize: UInt32,
        expectedSha: Data,
        encryptionKey: Data?
    ) throws -> Data {
        let payload: Data
        if encrypted {
            guard let key = encryptionKey, key.count == 32 else {
                throw StS2Workshop.Failure("云端文件已加密，但未获取到有效的 Steam 客户端加密密钥。")
            }
            payload = try ContentDecryptor.decryptChunk(encryptedData: wireData, depotKey: key)
        } else {
            payload = wireData
        }

        let rawSize = Int(expectedRawSize)
        guard rawSize <= maxSaveFileBytes else {
            throw StS2Workshop.Failure("云存档文件体积异常（\(rawSize) 字节），已拒绝写入。")
        }

        func matches(_ candidate: Data) -> Bool {
            if rawSize > 0 && candidate.count != rawSize { return false }
            if expectedSha.count == Int(CC_SHA1_DIGEST_LENGTH) && sha1(candidate) != expectedSha { return false }
            return true
        }

        // 0. Empty file
        if rawSize == 0 && matches(Data()) {
            return Data()
        }

        // 1. Uncompressed raw bytes
        if matches(payload) {
            return payload
        }

        // 2. Single-entry PKZip (Steam Cloud's primary compression format)
        if payload.count >= 30 && payload.prefix(4).elementsEqual([0x50, 0x4B, 0x03, 0x04]) {
            let cap = rawSize > 0 ? rawSize : min(max(payload.count * 10, 64 * 1024), maxSaveFileBytes)
            var out = Data(count: cap)
            var produced = 0
            let rc = payload.withUnsafeBytes { inPtr in
                out.withUnsafeMutableBytes { outPtr in
                    chunk_zip_decode(
                        inPtr.bindMemory(to: UInt8.self).baseAddress, payload.count,
                        outPtr.bindMemory(to: UInt8.self).baseAddress, cap,
                        &produced
                    )
                }
            }
            if rc == 0 {
                out.count = produced
                if matches(out) { return out }
            }
            if let fallbackZip = try? DepotDownloader.unzipSingleFile(payload), matches(fallbackZip) {
                return fallbackZip
            }
        }

        // 3. GZip / Zlib container (windowBits = MAX_WBITS + 32 auto-detects both)
        if let inflated = zlibInflate(payload, windowBits: 15 + 32, expectedSize: rawSize), matches(inflated) {
            return inflated
        }

        // 4. Raw deflate stream
        if let rawDeflated = zlibInflate(payload, windowBits: -15, expectedSize: rawSize), matches(rawDeflated) {
            return rawDeflated
        }

        // 5. Steam VZip / VZstd / LZMA container fallback
        if let decompressed = try? ContentDecryptor.decompressChunk(compressedData: payload, expectedSize: rawSize),
           matches(decompressed) {
            return decompressed
        }

        let tag = ContentDecryptor.formatTag(payload)
        throw StS2Workshop.Failure("云存档解码或 SHA-1 校验失败（传输 \(payload.count)B，期望 \(rawSize)B，头标识 \(tag)）。为保护本地存档已中止写入。")
    }

    private nonisolated static func zlibInflate(_ data: Data, windowBits: Int32, expectedSize: Int) -> Data? {
        guard !data.isEmpty else { return Data() }
        var strm = z_stream()
        var output = Data()
        if expectedSize > 0 && expectedSize <= maxSaveFileBytes {
            output.reserveCapacity(expectedSize)
        }
        var chunk = [UInt8](repeating: 0, count: 32 * 1024)
        var ok = false
        data.withUnsafeBytes { src in
            guard let base = src.bindMemory(to: UInt8.self).baseAddress else { return }
            strm.next_in = UnsafeMutablePointer(mutating: base)
            strm.avail_in = uInt(data.count)
            guard inflateInit2_(&strm, windowBits, ZLIB_VERSION, Int32(MemoryLayout<z_stream>.size)) == Z_OK else { return }
            defer { inflateEnd(&strm) }
            while true {
                let prevOut = strm.total_out
                let status: Int32 = chunk.withUnsafeMutableBufferPointer { dst in
                    strm.next_out = dst.baseAddress
                    strm.avail_out = uInt(dst.count)
                    return inflate(&strm, Z_NO_FLUSH)
                }
                let produced = Int(strm.total_out - prevOut)
                if produced > 0 {
                    if output.count + produced > maxSaveFileBytes { return }
                    output.append(contentsOf: chunk[0..<produced])
                }
                if status == Z_STREAM_END {
                    ok = true
                    return
                }
                if status != Z_OK && status != Z_BUF_ERROR {
                    return
                }
                if status == Z_BUF_ERROR && produced == 0 {
                    return
                }
            }
        }
        return ok ? output : nil
    }
}

// MARK: - STS2 Save Path Mapping, Local Scanner & Automatic Backup Manager

enum CloudSyncScope: String, CaseIterable, Identifiable, Sendable {
    case all = "all"
    case vanilla = "vanilla"
    case modded = "modded"

    var id: String { rawValue }

    var title: String {
        switch self {
        case .all: return "全部存档"
        case .vanilla: return "仅原版"
        case .modded: return "仅模组"
        }
    }
}

enum CloudFileDiffStatus: String, Sendable {
    case synced
    case cloudNewer
    case localNewer
    case cloudOnly
    case localOnly
    case conflict

    var label: String {
        switch self {
        case .synced: return "已同步"
        case .cloudNewer: return "云端较新"
        case .localNewer: return "本地较新"
        case .cloudOnly: return "仅云端"
        case .localOnly: return "仅本地"
        case .conflict: return "时间相近"
        }
    }

    var color: Color {
        switch self {
        case .synced: return .green
        case .cloudNewer: return .cyan
        case .localNewer: return .orange
        case .cloudOnly: return .blue
        case .localOnly: return .purple
        case .conflict: return .yellow
        }
    }
}

struct LocalSaveFile: Equatable, Sendable {
    var relativePath: String
    var size: UInt64
    var modifiedAt: UInt64
    var sha1: Data
}

struct CloudRemoteFile: Equatable, Sendable {
    /// Exact filename expected by Steam Cloud RPCs (ClientFileDownload / ClientBeginFileUpload).
    var cloudFilename: String
    /// Relative path under Documents/default/1/ (e.g. "profile1/saves/progress.save").
    var relativePath: String
    var rawFileSize: UInt32
    var timestamp: UInt64
    var sha1: Data
    var machineName: String
    /// True if Steam marked this file as Deleted (persist_state == 2).
    var isDeleted: Bool
}

struct CloudFileEntry: Identifiable, Equatable, Sendable {
    var id: String { relativePath.lowercased() }
    var relativePath: String
    var cloudFilename: String
    var isModded: Bool
    var isHistoryRun: Bool
    var profileSlot: Int?
    var displayTitle: String
    var local: LocalSaveFile?
    var cloud: CloudRemoteFile?
    var status: CloudFileDiffStatus

    func matches(scope: CloudSyncScope) -> Bool {
        switch scope {
        case .all: return true
        case .vanilla: return !isModded
        case .modded: return isModded
        }
    }
}

struct SaveBackupSnapshot: Identifiable, Equatable, Sendable {
    var id: String { folderName }
    var folderName: String
    var createdAt: Date
    var fileCount: Int
    var totalBytes: UInt64
}

private enum StS2SaveFileHelper {
    /// iOS STS2 local save directory: user://default/1/ -> <AppContainer>/Documents/default/1/
    nonisolated static var saveRootDir: URL {
        FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("default", isDirectory: true)
            .appendingPathComponent("1", isDirectory: true)
    }

    /// Pre-sync automatic backup snapshots directory: Documents/.sts2_cloud_backups/
    nonisolated static var backupsRootDir: URL {
        FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0]
            .appendingPathComponent(".sts2_cloud_backups", isDirectory: true)
    }

    static let maxKeptBackups = 8

    private static let excludedFileNames: Set<String> = [
        "settings.save",
        ".ds_store",
        "thumbs.db",
    ]

    private static let excludedExtensions: Set<String> = [
        "backup", "pre-repair", "corrupt", "tmp", "bak", "log", "part", "lock",
    ]

    private nonisolated static func makeBackupFolderFormatter() -> DateFormatter {
        let df = DateFormatter()
        df.locale = Locale(identifier: "en_US_POSIX")
        df.dateFormat = "yyyyMMdd_HHmmss"
        return df
    }

    nonisolated static func combineCloudPath(prefix: String?, fileName: String) -> String {
        let cleanFile = fileName.replacingOccurrences(of: "\\", with: "/")
        guard let rawPrefix = prefix, !rawPrefix.isEmpty else {
            return cleanFile
        }
        let cleanPrefix = rawPrefix.replacingOccurrences(of: "\\", with: "/")
        if cleanPrefix.hasSuffix("/") {
            return cleanPrefix + cleanFile.trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        }
        if cleanFile.hasPrefix("/") {
            return cleanPrefix + cleanFile
        }
        return cleanPrefix + "/" + cleanFile
    }

    /// Maps a Steam Cloud path into a safe relative path under Documents/default/1/.
    /// Returns nil for foreign Auto-Cloud roots, path traversal, settings.save, or backup files.
    nonisolated static func normalizeCloudPathToLocalRelative(_ cloudPath: String) -> String? {
        var path = cloudPath.replacingOccurrences(of: "\\", with: "/").trimmingCharacters(in: .whitespacesAndNewlines)
        guard !path.isEmpty else { return nil }

        // Strip known ISteamRemoteStorage root prefixes if present.
        let lower = path.lowercased()
        for rootPrefix in ["%steamcloudroot%/", "%root%/", "remote/"] {
            if lower.hasPrefix(rootPrefix) {
                path = String(path.dropFirst(rootPrefix.count))
                break
            }
        }
        while path.hasPrefix("/") {
            path.removeFirst()
        }

        // Any remaining %Token% belongs to a foreign Auto-Cloud root, not STS2's remote/ save dir.
        if path.hasPrefix("%") || path.contains("%") {
            return nil
        }

        return validateSyncableRelativePath(path, allowExtraCloudSaves: true)
    }

    /// Validates a relative save path under Documents/default/1/.
    /// Strictly blocks settings.save, backup/temp files, mod_data/, hidden files, and path traversal.
    nonisolated static func validateSyncableRelativePath(_ raw: String, allowExtraCloudSaves: Bool) -> String? {
        let normalized = raw.replacingOccurrences(of: "\\", with: "/")
        let parts = normalized.split(separator: "/", omittingEmptySubsequences: true).map(String.init)
        guard !parts.isEmpty, parts.count <= 8, normalized.utf8.count < 512 else { return nil }

        for part in parts {
            if part == "." || part == ".." || part.hasPrefix(".") || part.contains(":") {
                return nil
            }
            if part.unicodeScalars.contains(where: { $0.value < 0x20 }) {
                return nil
            }
        }

        let joined = parts.joined(separator: "/")
        let lowerParts = parts.map { $0.lowercased() }
        let fileName = lowerParts.last ?? ""

        if excludedFileNames.contains(fileName) { return nil }
        if lowerParts.contains("mod_data") { return nil }

        let dotParts = fileName.split(separator: ".").map(String.init)
        if let ext = dotParts.last, excludedExtensions.contains(ext) {
            return nil
        }
        if fileName.contains(".backup") || fileName.contains(".pre-repair") || fileName.contains(".corrupt") {
            return nil
        }

        // Check STS2 canonical save schema:
        //   [modded/]profile.save
        //   [modded/]profile{1..9}/saves/{progress,prefs,current_run,current_run_mp}.save
        //   [modded/]profile{1..9}/saves/history/*.run
        let stripped = lowerParts.first == "modded" ? Array(lowerParts.dropFirst()) : lowerParts
        guard !stripped.isEmpty else { return nil }

        if stripped.count == 1 && stripped[0] == "profile.save" {
            return joined
        }

        if stripped.count >= 3,
           stripped[0].hasPrefix("profile"),
           let slotNum = Int(stripped[0].dropFirst("profile".count)),
           slotNum >= 1 && slotNum <= 9,
           stripped[1] == "saves" {
            if stripped.count == 3 {
                let coreNames: Set<String> = [
                    "progress.save", "prefs.save", "current_run.save", "current_run_mp.save"
                ]
                if coreNames.contains(stripped[2]) {
                    return joined
                }
                if allowExtraCloudSaves && (stripped[2].hasSuffix(".save") || stripped[2].hasSuffix(".run")) {
                    return joined
                }
            } else if stripped.count == 4 && stripped[2] == "history" && stripped[3].hasSuffix(".run") {
                return joined
            }
        }

        if allowExtraCloudSaves && (fileName.hasSuffix(".save") || fileName.hasSuffix(".run")) {
            return joined
        }

        return nil
    }

    nonisolated static func isCurrentRunFile(_ relativePath: String) -> Bool {
        let name = relativePath.lowercased().split(separator: "/").last.map(String.init) ?? ""
        return name == "current_run.save" || name == "current_run_mp.save"
    }

    nonisolated static func classify(_ relativePath: String) -> (isModded: Bool, isHistoryRun: Bool, profileSlot: Int?, title: String) {
        let lowerParts = relativePath.lowercased().split(separator: "/").map(String.init)
        let isModded = lowerParts.first == "modded"
        let stripped = isModded ? Array(lowerParts.dropFirst()) : lowerParts

        if stripped.count == 1 && stripped[0] == "profile.save" {
            return (isModded, false, nil, "账号槽位配置")
        }

        var slot: Int? = nil
        if let first = stripped.first, first.hasPrefix("profile"),
           let n = Int(first.dropFirst("profile".count)) {
            slot = n
        }
        let slotPrefix = slot.map { "槽位 \($0) · " } ?? ""

        if stripped.count >= 4 && stripped[1] == "saves" && stripped[2] == "history" {
            let runName = relativePath.split(separator: "/").last.map(String.init) ?? stripped[3]
            return (isModded, true, slot, "\(slotPrefix)历史战绩 \(runName)")
        }

        let file = stripped.last ?? relativePath
        switch file {
        case "progress.save":
            return (isModded, false, slot, "\(slotPrefix)游戏进度与解锁")
        case "current_run.save":
            return (isModded, false, slot, "\(slotPrefix)当前单人对局")
        case "current_run_mp.save":
            return (isModded, false, slot, "\(slotPrefix)当前多人对局")
        case "prefs.save":
            return (isModded, false, slot, "\(slotPrefix)玩法偏好设置")
        default:
            return (isModded, false, slot, "\(slotPrefix)\(file)")
        }
    }

    nonisolated static func scanLocalSaves() -> [String: LocalSaveFile] {
        let fm = FileManager.default
        let root = saveRootDir
        guard fm.fileExists(atPath: root.path) else { return [:] }

        var result: [String: LocalSaveFile] = [:]
        let keys: [URLResourceKey] = [.isRegularFileKey, .isSymbolicLinkKey, .fileSizeKey, .contentModificationDateKey]
        guard let enumerator = fm.enumerator(
            at: root,
            includingPropertiesForKeys: keys,
            options: [.skipsHiddenFiles, .skipsPackageDescendants]
        ) else { return [:] }

        let rootPath = root.standardizedFileURL.path
        let prefix = rootPath.hasSuffix("/") ? rootPath : (rootPath + "/")

        for case let fileURL as URL in enumerator {
            guard let values = try? fileURL.resourceValues(forKeys: Set(keys)),
                  values.isRegularFile == true,
                  values.isSymbolicLink != true else { continue }

            let fullPath = fileURL.standardizedFileURL.path
            guard fullPath.hasPrefix(prefix) else { continue }
            let rawRel = String(fullPath.dropFirst(prefix.count))
            guard let validRel = validateSyncableRelativePath(rawRel, allowExtraCloudSaves: false) else { continue }

            let size = UInt64(max(values.fileSize ?? 0, 0))
            // Skip corrupt 0-byte or absurdly huge files.
            guard size > 0 && size <= UInt64(SteamCloudCrypto.maxSaveFileBytes) else { continue }
            guard let data = try? Data(contentsOf: fileURL), !data.isEmpty else { continue }

            let mtime = UInt64(max((values.contentModificationDate ?? Date()).timeIntervalSince1970, 0))
            let sha = SteamCloudCrypto.sha1(data)
            result[validRel.lowercased()] = LocalSaveFile(
                relativePath: validRel,
                size: UInt64(data.count),
                modifiedAt: mtime,
                sha1: sha
            )
        }
        return result
    }

    nonisolated static func localURL(for relativePath: String) throws -> URL {
        guard let safeRel = validateSyncableRelativePath(relativePath, allowExtraCloudSaves: true) else {
            throw StS2Workshop.Failure("无效的本地存档路径：\(relativePath)")
        }
        let root = saveRootDir.standardizedFileURL
        var target = root
        for part in safeRel.split(separator: "/").map(String.init) {
            target.appendPathComponent(part, isDirectory: false)
        }
        let resolved = target.standardizedFileURL
        guard resolved.path.hasPrefix(root.path + "/") else {
            throw StS2Workshop.Failure("存档路径超出安全目录范围：\(relativePath)")
        }
        return resolved
    }

    nonisolated static func writeLocalSave(relativePath: String, data: Data, modifiedTimestamp: UInt64) throws {
        let target = try localURL(for: relativePath)
        let fm = FileManager.default
        try fm.createDirectory(at: target.deletingLastPathComponent(), withIntermediateDirectories: true)
        try data.write(to: target, options: .atomic)
        if modifiedTimestamp > 0 {
            let date = Date(timeIntervalSince1970: TimeInterval(modifiedTimestamp))
            try? fm.setAttributes([.modificationDate: date], ofItemAtPath: target.path)
        }
    }

    nonisolated static func createBackupSnapshot() throws -> SaveBackupSnapshot? {
        let locals = scanLocalSaves()
        guard !locals.isEmpty else { return nil }

        let fm = FileManager.default
        let root = backupsRootDir
        try fm.createDirectory(at: root, withIntermediateDirectories: true)

        let now = Date()
        let baseName = makeBackupFolderFormatter().string(from: now)
        var folderName = baseName
        var suffix = 1
        while fm.fileExists(atPath: root.appendingPathComponent(folderName).path) {
            folderName = "\(baseName)_\(suffix)"
            suffix += 1
        }
        let snapshotDir = root.appendingPathComponent(folderName, isDirectory: true)
        try fm.createDirectory(at: snapshotDir, withIntermediateDirectories: true)

        var copiedCount = 0
        var copiedBytes: UInt64 = 0
        for file in locals.values {
            let src = try localURL(for: file.relativePath)
            var dst = snapshotDir
            for part in file.relativePath.split(separator: "/").map(String.init) {
                dst.appendPathComponent(part, isDirectory: false)
            }
            try fm.createDirectory(at: dst.deletingLastPathComponent(), withIntermediateDirectories: true)
            try fm.copyItem(at: src, to: dst)
            copiedCount += 1
            copiedBytes += file.size
        }

        pruneOldBackups()
        return SaveBackupSnapshot(
            folderName: folderName,
            createdAt: now,
            fileCount: copiedCount,
            totalBytes: copiedBytes
        )
    }

    nonisolated static func listBackups() -> [SaveBackupSnapshot] {
        let fm = FileManager.default
        let root = backupsRootDir
        guard let dirs = try? fm.contentsOfDirectory(
            at: root,
            includingPropertiesForKeys: [.isDirectoryKey, .creationDateKey, .contentModificationDateKey],
            options: [.skipsHiddenFiles]
        ) else { return [] }

        var snapshots: [SaveBackupSnapshot] = []
        for dir in dirs {
            guard (try? dir.resourceValues(forKeys: [.isDirectoryKey]).isDirectory) == true else { continue }
            var count = 0
            var bytes: UInt64 = 0
            if let enumerator = fm.enumerator(
                at: dir,
                includingPropertiesForKeys: [.isRegularFileKey, .fileSizeKey],
                options: [.skipsHiddenFiles]
            ) {
                for case let f as URL in enumerator {
                    guard let vals = try? f.resourceValues(forKeys: [.isRegularFileKey, .fileSizeKey]),
                          vals.isRegularFile == true else { continue }
                    count += 1
                    bytes += UInt64(max(vals.fileSize ?? 0, 0))
                }
            }
            guard count > 0 else { continue }
            let name = dir.lastPathComponent
            let parsedDate = makeBackupFolderFormatter().date(from: String(name.prefix(15)))
                ?? (try? dir.resourceValues(forKeys: [.creationDateKey]).creationDate)
                ?? Date()
            snapshots.append(SaveBackupSnapshot(
                folderName: name,
                createdAt: parsedDate,
                fileCount: count,
                totalBytes: bytes
            ))
        }
        return snapshots.sorted { $0.createdAt > $1.createdAt }
    }

    nonisolated static func restoreBackup(_ snapshot: SaveBackupSnapshot) throws -> Int {
        let fm = FileManager.default
        let snapshotDir = backupsRootDir.appendingPathComponent(snapshot.folderName, isDirectory: true)
        guard fm.fileExists(atPath: snapshotDir.path) else {
            throw StS2Workshop.Failure("找不到备份目录：\(snapshot.folderName)")
        }

        // Remove only current syncable save files so settings.save and mod_data/ stay completely untouched.
        let currentLocals = scanLocalSaves()
        for file in currentLocals.values {
            if let url = try? localURL(for: file.relativePath) {
                try? fm.removeItem(at: url)
            }
        }

        let rootPath = snapshotDir.standardizedFileURL.path
        let prefix = rootPath.hasSuffix("/") ? rootPath : (rootPath + "/")
        guard let enumerator = fm.enumerator(
            at: snapshotDir,
            includingPropertiesForKeys: [.isRegularFileKey, .contentModificationDateKey],
            options: [.skipsHiddenFiles]
        ) else {
            throw StS2Workshop.Failure("无法读取备份文件列表。")
        }

        var restored = 0
        for case let src as URL in enumerator {
            guard let vals = try? src.resourceValues(forKeys: [.isRegularFileKey, .contentModificationDateKey]),
                  vals.isRegularFile == true else { continue }
            let full = src.standardizedFileURL.path
            guard full.hasPrefix(prefix) else { continue }
            let rel = String(full.dropFirst(prefix.count))
            guard let validRel = validateSyncableRelativePath(rel, allowExtraCloudSaves: true) else { continue }
            let data = try Data(contentsOf: src)
            let mtime = UInt64(max((vals.contentModificationDate ?? Date()).timeIntervalSince1970, 0))
            try writeLocalSave(relativePath: validRel, data: data, modifiedTimestamp: mtime)
            restored += 1
        }
        return restored
    }

    nonisolated private static func pruneOldBackups() {
        let all = listBackups()
        guard all.count > maxKeptBackups else { return }
        let fm = FileManager.default
        for old in all.dropFirst(maxKeptBackups) {
            try? fm.removeItem(at: backupsRootDir.appendingPathComponent(old.folderName, isDirectory: true))
        }
    }
}

// MARK: - Steam Cloud Sync Model

@MainActor
final class StS2CloudSyncModel: ObservableObject {
    static let shared = StS2CloudSyncModel()

    @Published private(set) var entries: [CloudFileEntry] = []
    @Published private(set) var quota: CloudQuotaInfo?
    @Published private(set) var changeNumber: UInt64 = 0
    @Published private(set) var backups: [SaveBackupSnapshot] = []
    @Published private(set) var loading: Bool = false
    @Published private(set) var syncing: Bool = false
    @Published private(set) var progressFraction: Double = 0
    @Published private(set) var progressLabel: String = ""
    @Published private(set) var lastRefreshedAt: Date?
    @Published private(set) var lastSyncMessage: String?
    @Published var hasPendingRestart: Bool = false
    @Published var error: String?

    var isBusy: Bool { loading || syncing }

    private var deletedCloudFiles: [String: CloudRemoteFile] = [:]
    private var cachedEncryptionKey: Data?
    private var cloudPathPrefixHint: String = ""
    private var activeTask: Task<Void, Never>?

    private var steam: StS2SteamAccount { StS2SteamAccount.shared }

    private static let clientIDDefaultsKey = "sts2mono.cloud.clientID"

    private static let transferSession: URLSession = {
        let cfg = URLSessionConfiguration.ephemeral
        cfg.urlCache = nil
        cfg.httpCookieStorage = nil
        cfg.requestCachePolicy = .reloadIgnoringLocalCacheData
        cfg.timeoutIntervalForRequest = 30
        cfg.timeoutIntervalForResource = 120
        return URLSession(configuration: cfg)
    }()

    private init() {
        backups = StS2SaveFileHelper.listBackups()
    }

    private func stableClientID() -> UInt64 {
        if let existing = UserDefaults.standard.object(forKey: Self.clientIDDefaultsKey) as? UInt64, existing != 0 {
            return existing
        }
        var value: UInt64 = 0
        repeat {
            value = UInt64.random(in: 1...UInt64.max)
        } while value == 0
        UserDefaults.standard.set(value, forKey: Self.clientIDDefaultsKey)
        return value
    }

    func clearState() {
        activeTask?.cancel()
        activeTask = nil
        entries = []
        quota = nil
        changeNumber = 0
        deletedCloudFiles = [:]
        cachedEncryptionKey = nil
        cloudPathPrefixHint = ""
        loading = false
        syncing = false
        progressFraction = 0
        progressLabel = ""
        lastRefreshedAt = nil
        lastSyncMessage = nil
        error = nil
    }

    func cancelActiveOperation() {
        activeTask?.cancel()
    }

    func reloadLocalOnly() {
        backups = StS2SaveFileHelper.listBackups()
    }

    // MARK: - Refresh Remote Changelist & Local Diff

    func refresh() async {
        guard !syncing else { return }
        guard steam.workshopReady else {
            backups = StS2SaveFileHelper.listBackups()
            return
        }
        loading = true
        error = nil
        defer { loading = false }

        do {
            // 1. Scan local saves & backups off-main
            let localTask = Task.detached(priority: .userInitiated) {
                (StS2SaveFileHelper.scanLocalSaves(), StS2SaveFileHelper.listBackups())
            }

            // 2. Fetch full Steam Cloud file changelist (synced_change_number = 0)
            let req = CCloud_GetAppFileChangelist_Request(appID: StS2Workshop.appID, syncedChangeNumber: 0)
            let (eresult, body) = try await steam.workshopCall(.cloudGetAppFileChangelist, timeout: 25) { _ in
                req.serialize()
            }
            try Self.check(eresult, context: "获取云存档列表")
            let changelist = try CCloud_GetAppFileChangelist_Response.deserialize(from: body)

            // 3. Fetch quota usage (best-effort; do not fail refresh if unavailable)
            let quotaReq = CCloud_ClientGetAppQuotaUsage_Request(appID: StS2Workshop.appID)
            if let (qRes, qBody) = try? await steam.workshopCall(.cloudClientGetAppQuotaUsage, timeout: 15, body: { _ in
                quotaReq.serialize()
            }), qRes == 1 || qRes == 0,
               let parsedQuota = try? CloudQuotaInfo.deserialize(from: qBody) {
                quota = parsedQuota
            }

            let (localMap, snapshotList) = await localTask.value
            try Task.checkCancellation()

            changeNumber = changelist.currentChangeNumber
            backups = snapshotList
            rebuildEntries(changelist: changelist, localMap: localMap)
            lastRefreshedAt = Date()
            SteamLog.event("[sts2-cloud] refreshed change=\(changeNumber) entries=\(entries.count) local=\(localMap.count)")
        } catch is CancellationError {
        } catch {
            report(error, context: "刷新云存档状态")
        }
    }

    private func rebuildEntries(changelist: CCloud_GetAppFileChangelist_Response, localMap: [String: LocalSaveFile]) {
        var activeCloud: [String: CloudRemoteFile] = [:]
        var deletedCloud: [String: CloudRemoteFile] = [:]
        var detectedPrefix = ""

        for info in changelist.files {
            let prefix: String?
            if let idx = info.pathPrefixIndex, Int(idx) < changelist.pathPrefixes.count {
                prefix = changelist.pathPrefixes[Int(idx)]
            } else {
                prefix = nil
            }
            let machine: String
            if let mIdx = info.machineNameIndex, Int(mIdx) < changelist.machineNames.count {
                machine = changelist.machineNames[Int(mIdx)]
            } else {
                machine = ""
            }

            let fullCloudPath = StS2SaveFileHelper.combineCloudPath(prefix: prefix, fileName: info.fileName)
            guard let localRel = StS2SaveFileHelper.normalizeCloudPathToLocalRelative(fullCloudPath) else {
                continue
            }

            // Detect whether existing cloud files use a root prefix such as "%SteamCloudRoot%/".
            if detectedPrefix.isEmpty {
                let lowerFull = fullCloudPath.lowercased()
                for rootPrefix in ["%steamcloudroot%/", "%root%/"] {
                    if lowerFull.hasPrefix(rootPrefix) {
                        detectedPrefix = String(fullCloudPath.prefix(rootPrefix.count))
                        break
                    }
                }
            }

            let remote = CloudRemoteFile(
                cloudFilename: fullCloudPath,
                relativePath: localRel,
                rawFileSize: info.rawFileSize,
                timestamp: info.timeStamp,
                sha1: info.shaFile,
                machineName: machine,
                isDeleted: info.persistState != 0
            )
            let key = localRel.lowercased()
            if info.persistState == 0 {
                // Keep latest persisted entry if duplicates ever appear.
                if let prev = activeCloud[key], prev.timestamp > remote.timestamp {
                    continue
                }
                activeCloud[key] = remote
            } else if info.persistState == 2 {
                if let prev = deletedCloud[key], prev.timestamp > remote.timestamp {
                    continue
                }
                deletedCloud[key] = remote
            }
        }

        cloudPathPrefixHint = detectedPrefix
        deletedCloudFiles = deletedCloud

        let allKeys = Set(localMap.keys).union(activeCloud.keys)
        var built: [CloudFileEntry] = []
        built.reserveCapacity(allKeys.count)

        for key in allKeys {
            let local = localMap[key]
            let cloud = activeCloud[key]
            let relPath = local?.relativePath ?? cloud?.relativePath ?? key
            let cloudName = cloud?.cloudFilename ?? (cloudPathPrefixHint + relPath)
            let info = StS2SaveFileHelper.classify(relPath)

            let status: CloudFileDiffStatus
            switch (local, cloud) {
            case let (l?, c?):
                if l.sha1 == c.sha1 {
                    status = .synced
                } else if c.timestamp > l.modifiedAt + 3 {
                    status = .cloudNewer
                } else if l.modifiedAt > c.timestamp + 3 {
                    status = .localNewer
                } else {
                    status = .conflict
                }
            case (nil, _?):
                status = .cloudOnly
            case (_?, nil):
                status = .localOnly
            case (nil, nil):
                continue
            }

            built.append(CloudFileEntry(
                relativePath: relPath,
                cloudFilename: cloudName,
                isModded: info.isModded,
                isHistoryRun: info.isHistoryRun,
                profileSlot: info.profileSlot,
                displayTitle: info.title,
                local: local,
                cloud: cloud,
                status: status
            ))
        }

        entries = built.sorted { lhs, rhs in
            if lhs.isModded != rhs.isModded { return !lhs.isModded && rhs.isModded }
            if lhs.isHistoryRun != rhs.isHistoryRun { return !lhs.isHistoryRun && rhs.isHistoryRun }
            let ls = lhs.profileSlot ?? 0
            let rs = rhs.profileSlot ?? 0
            if ls != rs { return ls < rs }
            return lhs.relativePath.localizedStandardCompare(rhs.relativePath) == .orderedAscending
        }
    }

    // MARK: - Sync Actions

    /// Smart two-way sync:
    /// - Downloads cloudOnly + cloudNewer (after automatic local backup)
    /// - Uploads localOnly + localNewer in one Steam Cloud upload batch
    /// - Leaves ambiguous near-simultaneous conflicts untouched and reports them clearly
    func syncSmart(scope: CloudSyncScope) {
        startOperation { [weak self] in
            guard let self else { return }
            try await self.refreshForOperation(strict: true)
            let scoped = self.entries.filter { $0.matches(scope: scope) }
            let toDownload = scoped.filter { $0.status == .cloudOnly || $0.status == .cloudNewer }
            let toUpload = scoped.filter { $0.status == .localOnly || $0.status == .localNewer }
            let conflicts = scoped.filter { $0.status == .conflict }

            if toDownload.isEmpty && toUpload.isEmpty {
                if conflicts.isEmpty {
                    self.lastSyncMessage = "「\(scope.title)」已完全同步，无需传输。"
                } else {
                    self.lastSyncMessage = "发现 \(conflicts.count) 个修改时间相近的差异文件，请手动选择「从云端拉取」或「上传本地」。"
                }
                return
            }

            var downloaded = 0
            var uploaded = 0
            var backedUp = false

            if !toDownload.isEmpty {
                backedUp = try await self.createAutoBackupIfNeeded()
                downloaded = try await self.downloadEntries(toDownload, totalWork: toDownload.count + toUpload.count, completedOffset: 0)
            }

            if !toUpload.isEmpty {
                uploaded = try await self.uploadEntries(toUpload, totalWork: toDownload.count + toUpload.count, completedOffset: downloaded)
            }

            if downloaded > 0 {
                self.hasPendingRestart = true
            }

            try? await self.refreshForOperation(strict: false)
            var parts: [String] = []
            if downloaded > 0 { parts.append("已下载 \(downloaded) 个") }
            if uploaded > 0 { parts.append("已上传 \(uploaded) 个") }
            if backedUp { parts.append("已自动备份覆盖前本地存档") }
            if !conflicts.isEmpty { parts.append("跳过 \(conflicts.count) 个时间相近冲突文件") }
            self.lastSyncMessage = "智能同步完成：" + parts.joined(separator: "，") + "。"
            SteamLog.event("[sts2-cloud] smart sync done scope=\(scope.rawValue) down=\(downloaded) up=\(uploaded) conflicts=\(conflicts.count)")
        }
    }

    /// Pulls all active cloud files in scope onto iOS (creates automatic local backup first).
    func pullFromCloud(scope: CloudSyncScope) {
        startOperation { [weak self] in
            guard let self else { return }
            try await self.refreshForOperation(strict: true)
            let scoped = self.entries.filter { $0.matches(scope: scope) }
            let toDownload = scoped.filter { $0.cloud != nil && $0.status != .synced }
            let staleCurrentRuns = scoped.filter { entry in
                guard entry.cloud == nil, let local = entry.local,
                      StS2SaveFileHelper.isCurrentRunFile(entry.relativePath),
                      let deleted = self.deletedCloudFiles[entry.id] else {
                    return false
                }
                return deleted.timestamp > local.modifiedAt + 3
            }

            if toDownload.isEmpty && staleCurrentRuns.isEmpty {
                self.lastSyncMessage = "「\(scope.title)」本地与云端一致，无需拉取。"
                return
            }

            let backedUp = try await self.createAutoBackupIfNeeded()
            let downloaded = try await self.downloadEntries(toDownload, totalWork: max(toDownload.count, 1), completedOffset: 0)

            var clearedStaleRuns = 0
            for stale in staleCurrentRuns {
                if let url = try? StS2SaveFileHelper.localURL(for: stale.relativePath) {
                    try? FileManager.default.removeItem(at: url)
                    clearedStaleRuns += 1
                }
            }

            if downloaded > 0 || clearedStaleRuns > 0 {
                self.hasPendingRestart = true
            }

            try? await self.refreshForOperation(strict: false)
            var parts: [String] = ["已从 Steam 云端拉取 \(downloaded) 个文件"]
            if clearedStaleRuns > 0 { parts.append("清理 \(clearedStaleRuns) 个云端已结束的对局存档") }
            if backedUp { parts.append("原本地存档已自动备份") }
            self.lastSyncMessage = parts.joined(separator: "，") + "。请重启游戏加载最新进度。"
            SteamLog.event("[sts2-cloud] pull done scope=\(scope.rawValue) down=\(downloaded) clearedRuns=\(clearedStaleRuns)")
        }
    }

    /// Uploads all local save files in scope that differ from Steam Cloud (skips identical SHA-1 files).
    func pushToCloud(scope: CloudSyncScope) {
        startOperation { [weak self] in
            guard let self else { return }
            try await self.refreshForOperation(strict: true)
            let scoped = self.entries.filter { $0.matches(scope: scope) }
            let toUpload = scoped.filter { $0.local != nil && $0.status != .synced }
            let skipped = scoped.filter { $0.local != nil && $0.status == .synced }.count

            if toUpload.isEmpty {
                self.lastSyncMessage = "「\(scope.title)」所有本地存档均已与云端一致（\(skipped) 个无需上传）。"
                return
            }

            let uploaded = try await self.uploadEntries(toUpload, totalWork: toUpload.count, completedOffset: 0)
            try? await self.refreshForOperation(strict: false)
            if skipped > 0 {
                self.lastSyncMessage = "已上传 \(uploaded) 个本地存档到 Steam 云端（跳过 \(skipped) 个完全一致文件）。"
            } else {
                self.lastSyncMessage = "已上传 \(uploaded) 个本地存档到 Steam 云端。"
            }
            SteamLog.event("[sts2-cloud] push done scope=\(scope.rawValue) up=\(uploaded) skipped=\(skipped)")
        }
    }

    /// Restores a previously created automatic local save backup.
    func restoreBackup(_ snapshot: SaveBackupSnapshot) {
        startOperation { [weak self] in
            guard let self else { return }
            self.progressLabel = "正在备份当前存档并恢复 \(snapshot.folderName)…"
            self.progressFraction = 0.4
            let restoredCount: Int = try await Task.detached(priority: .userInitiated) {
                _ = try? StS2SaveFileHelper.createBackupSnapshot()
                return try StS2SaveFileHelper.restoreBackup(snapshot)
            }.value
            self.progressFraction = 1.0
            self.hasPendingRestart = true
            self.backups = StS2SaveFileHelper.listBackups()
            if self.steam.workshopReady {
                try? await self.refreshForOperation(strict: false)
            }
            self.lastSyncMessage = "已从本地备份恢复 \(restoredCount) 个存档文件，请完全退出并重启游戏生效。"
            SteamLog.event("[sts2-cloud] restored backup \(snapshot.folderName) count=\(restoredCount)")
        }
    }

    // MARK: - Internal Transfer Engine

    private func startOperation(_ body: @escaping @MainActor () async throws -> Void) {
        guard !isBusy else { return }
        activeTask?.cancel()
        activeTask = Task { @MainActor [weak self] in
            guard let self else { return }
            self.syncing = true
            self.error = nil
            self.progressFraction = 0
            self.progressLabel = "正在准备同步…"
            defer {
                self.syncing = false
                self.progressLabel = ""
                self.progressFraction = 0
                self.activeTask = nil
            }
            do {
                try await body()
            } catch is CancellationError {
                self.lastSyncMessage = "同步操作已取消。"
            } catch {
                self.report(error, context: "云存档同步")
            }
        }
    }

    private func refreshForOperation(strict: Bool) async throws {
        guard steam.workshopReady else {
            if strict {
                throw StS2Workshop.Failure("请先登录并验证拥有《杀戮尖塔2》正版许可的 Steam 账号。")
            }
            return
        }
        progressLabel = "正在与 Steam 云端比对存档…"
        let localTask = Task.detached(priority: .userInitiated) {
            (StS2SaveFileHelper.scanLocalSaves(), StS2SaveFileHelper.listBackups())
        }
        let req = CCloud_GetAppFileChangelist_Request(appID: StS2Workshop.appID, syncedChangeNumber: 0)
        do {
            let (eresult, body) = try await steam.workshopCall(.cloudGetAppFileChangelist, timeout: 25) { _ in
                req.serialize()
            }
            try Self.check(eresult, context: "获取云存档列表")
            let changelist = try CCloud_GetAppFileChangelist_Response.deserialize(from: body)
            let (localMap, snapshotList) = await localTask.value
            changeNumber = changelist.currentChangeNumber
            backups = snapshotList
            rebuildEntries(changelist: changelist, localMap: localMap)
            lastRefreshedAt = Date()
        } catch {
            if strict { throw error }
        }
        let quotaReq = CCloud_ClientGetAppQuotaUsage_Request(appID: StS2Workshop.appID)
        if let (qRes, qBody) = try? await steam.workshopCall(.cloudClientGetAppQuotaUsage, timeout: 15, body: { _ in
            quotaReq.serialize()
        }), qRes == 1 || qRes == 0,
           let parsedQuota = try? CloudQuotaInfo.deserialize(from: qBody) {
            quota = parsedQuota
        }
    }

    private func createAutoBackupIfNeeded() async throws -> Bool {
        progressLabel = "正在自动备份当前本地存档…"
        let snap = try await Task.detached(priority: .userInitiated) {
            try StS2SaveFileHelper.createBackupSnapshot()
        }.value
        backups = StS2SaveFileHelper.listBackups()
        return snap != nil
    }

    private func fetchClientEncryptionKey() async throws -> Data {
        if let cached = cachedEncryptionKey, cached.count == 32 {
            return cached
        }
        let (eresult, body) = try await steam.workshopCall(.cloudGetClientEncryptionKey, timeout: 20) { _ in
            Data()
        }
        try Self.check(eresult, context: "获取 Steam 云端加密密钥")
        let resp = try CCloud_GetClientEncryptionKey_Response.deserialize(from: body)
        guard resp.key.count == 32 else {
            throw StS2Workshop.Failure("Steam 返回了异常的云存档加密密钥（\(resp.key.count) 字节）。")
        }
        cachedEncryptionKey = resp.key
        return resp.key
    }

    private func downloadEntries(_ items: [CloudFileEntry], totalWork: Int, completedOffset: Int) async throws -> Int {
        var count = 0
        for (idx, entry) in items.enumerated() {
            try Task.checkCancellation()
            guard let remote = entry.cloud else { continue }
            progressLabel = "正在下载 (\(idx + 1)/\(items.count))：\(entry.displayTitle)"
            progressFraction = Double(completedOffset + idx) / Double(max(totalWork, 1))

            let req = CCloud_ClientFileDownload_Request(
                appID: StS2Workshop.appID,
                filename: remote.cloudFilename,
                realm: 1,
                forceProxy: false
            )
            let (eresult, body) = try await steam.workshopCall(.cloudClientFileDownload, timeout: 25) { _ in
                req.serialize()
            }
            try Self.check(eresult, context: "请求下载 \(entry.relativePath)")
            let resp = try CCloud_ClientFileDownload_Response.deserialize(from: body)
            if resp.isExplicitDelete {
                continue
            }
            guard !resp.urlHost.isEmpty else {
                throw StS2Workshop.Failure("Steam 未返回 \(entry.relativePath) 的下载地址。")
            }

            let scheme = resp.useHTTPS ? "https" : "http"
            let path = resp.urlPath.hasPrefix("/") ? resp.urlPath : ("/" + resp.urlPath)
            guard let url = URL(string: "\(scheme)://\(resp.urlHost)\(path)") else {
                throw StS2Workshop.Failure("无法解析 \(entry.relativePath) 的云端下载地址。")
            }

            var httpReq = URLRequest(url: url)
            httpReq.httpMethod = "GET"
            for header in resp.requestHeaders {
                if header.name.caseInsensitiveCompare("host") == .orderedSame { continue }
                httpReq.setValue(header.value, forHTTPHeaderField: header.name)
            }

            let (wireData, httpResp) = try await Self.transferSession.data(for: httpReq)
            let status = (httpResp as? HTTPURLResponse)?.statusCode ?? 0
            guard (200...299).contains(status) else {
                throw StS2Workshop.Failure("下载 \(entry.relativePath) 失败（HTTP \(status)）。")
            }

            let encKey: Data? = resp.encrypted ? try await fetchClientEncryptionKey() : nil
            let expectedRawSize = resp.rawFileSize > 0 ? resp.rawFileSize : remote.rawFileSize
            let expectedSha = resp.shaFile.count == 20 ? resp.shaFile : remote.sha1
            let targetTimestamp = resp.timeStamp > 0 ? resp.timeStamp : remote.timestamp

            let relPath = entry.relativePath
            let isEncrypted = resp.encrypted
            try await Task.detached(priority: .userInitiated) {
                let decoded = try SteamCloudCrypto.decodeDownloadedFile(
                    wireData: wireData,
                    encrypted: isEncrypted,
                    expectedRawSize: expectedRawSize,
                    expectedSha: expectedSha,
                    encryptionKey: encKey
                )
                try StS2SaveFileHelper.writeLocalSave(
                    relativePath: relPath,
                    data: decoded,
                    modifiedTimestamp: targetTimestamp
                )
            }.value

            count += 1
            progressFraction = Double(completedOffset + count) / Double(max(totalWork, 1))
        }
        return count
    }

    private func uploadEntries(_ items: [CloudFileEntry], totalWork: Int, completedOffset: Int) async throws -> Int {
        guard !items.isEmpty else { return 0 }

        // Read all candidate local payloads first so we fail fast before opening a Steam batch.
        progressLabel = "正在校验待上传本地存档…"
        struct PreparedUpload: Sendable {
            var entry: CloudFileEntry
            var rawData: Data
            var sha1: Data
            var timestamp: UInt64
        }

        let prepared: [PreparedUpload] = try await Task.detached(priority: .userInitiated) {
            var out: [PreparedUpload] = []
            for entry in items {
                let url = try StS2SaveFileHelper.localURL(for: entry.relativePath)
                let data = try Data(contentsOf: url)
                guard !data.isEmpty, data.count <= SteamCloudCrypto.maxSaveFileBytes else { continue }
                let attrs = try? url.resourceValues(forKeys: [.contentModificationDateKey])
                let mtime = UInt64(max((attrs?.contentModificationDate ?? Date()).timeIntervalSince1970, 1))
                out.append(PreparedUpload(
                    entry: entry,
                    rawData: data,
                    sha1: SteamCloudCrypto.sha1(data),
                    timestamp: mtime
                ))
            }
            return out
        }.value

        guard !prepared.isEmpty else { return 0 }

        // Step 1: BeginAppUploadBatch
        let beginBatchReq = CCloud_BeginAppUploadBatch_Request(
            appID: StS2Workshop.appID,
            machineName: SteamDevice.name,
            filesToUpload: prepared.map { $0.entry.cloudFilename },
            filesToDelete: [],
            clientID: stableClientID(),
            appBuildID: 0
        )
        let (batchRes, batchBody) = try await steam.workshopCall(.cloudBeginAppUploadBatch, timeout: 25) { _ in
            beginBatchReq.serialize()
        }
        try Self.check(batchRes, context: "开启 Steam 云端上传批次")
        let batchInfo = try CCloud_BeginAppUploadBatch_Response.deserialize(from: batchBody)
        let batchID = batchInfo.batchID
        guard batchID != 0 else {
            throw StS2Workshop.Failure("Steam 未返回有效的上传批次 ID，请稍后重试。")
        }

        var uploadedCount = 0
        do {
            for (idx, item) in prepared.enumerated() {
                try Task.checkCancellation()
                progressLabel = "正在上传 (\(idx + 1)/\(prepared.count))：\(item.entry.displayTitle)"
                progressFraction = Double(completedOffset + idx) / Double(max(totalWork, 1))

                let beginFileReq = CCloud_ClientBeginFileUpload_Request(
                    appID: StS2Workshop.appID,
                    fileSize: UInt32(item.rawData.count),
                    rawFileSize: UInt32(item.rawData.count),
                    fileSha: item.sha1,
                    timeStamp: item.timestamp,
                    filename: item.entry.cloudFilename,
                    platformsToSync: 0xFFFFFFFF,
                    cellID: steam.cellID,
                    canEncrypt: false,
                    isSharedFile: false,
                    uploadBatchID: batchID
                )
                let (beginFileRes, beginFileBody) = try await steam.workshopCall(.cloudClientBeginFileUpload, timeout: 25) { _ in
                    beginFileReq.serialize()
                }
                try Self.check(beginFileRes, context: "初始化上传 \(item.entry.relativePath)")
                let beginFileResp = try CCloud_ClientBeginFileUpload_Response.deserialize(from: beginFileBody)

                let uploadPayload: Data
                if beginFileResp.encryptFile {
                    let key = try await fetchClientEncryptionKey()
                    uploadPayload = try SteamCloudCrypto.encryptSymmetric(plaintext: item.rawData, key: key)
                } else {
                    uploadPayload = item.rawData
                }

                // Upload each storage block returned by Steam (0 blocks means server already deduplicated identical SHA-1).
                do {
                    for block in beginFileResp.blockRequests {
                        try Task.checkCancellation()
                        try await uploadBlock(block, payload: uploadPayload, relativePath: item.entry.relativePath)
                    }
                } catch {
                    // Inform Steam that this file transfer did not succeed before aborting the batch.
                    let abortReq = CCloud_ClientCommitFileUpload_Request(
                        transferSucceeded: false,
                        appID: StS2Workshop.appID,
                        fileSha: item.sha1,
                        filename: item.entry.cloudFilename
                    )
                    _ = try? await steam.workshopCall(.cloudClientCommitFileUpload, timeout: 15) { _ in
                        abortReq.serialize()
                    }
                    throw error
                }

                let commitReq = CCloud_ClientCommitFileUpload_Request(
                    transferSucceeded: true,
                    appID: StS2Workshop.appID,
                    fileSha: item.sha1,
                    filename: item.entry.cloudFilename
                )
                let (commitRes, commitBody) = try await steam.workshopCall(.cloudClientCommitFileUpload, timeout: 25) { _ in
                    commitReq.serialize()
                }
                try Self.check(commitRes, context: "提交文件 \(item.entry.relativePath)")
                let commitResp = try CCloud_ClientCommitFileUpload_Response.deserialize(from: commitBody)
                guard commitResp.fileCommitted else {
                    throw StS2Workshop.Failure("Steam 未确认提交 \(item.entry.relativePath)，请稍后重试。")
                }

                uploadedCount += 1
                progressFraction = Double(completedOffset + uploadedCount) / Double(max(totalWork, 1))
            }

            // Step 4: CompleteAppUploadBatchBlocking (EResult.OK = 1)
            progressLabel = "正在完成 Steam 云端批次提交…"
            try await completeUploadBatch(batchID: batchID, eresult: 1)
            return uploadedCount
        } catch {
            // Always close the batch on error/cancel so Steam never leaves the account locked.
            try? await completeUploadBatch(batchID: batchID, eresult: 2)
            throw error
        }
    }

    private func uploadBlock(_ block: ClientCloudFileUploadBlockDetails, payload: Data, relativePath: String) async throws {
        guard !block.urlHost.isEmpty else {
            throw StS2Workshop.Failure("Steam 未返回 \(relativePath) 的上传存储节点。")
        }
        let scheme = block.useHTTPS ? "https" : "http"
        let path = block.urlPath.hasPrefix("/") ? block.urlPath : ("/" + block.urlPath)
        guard let url = URL(string: "\(scheme)://\(block.urlHost)\(path)") else {
            throw StS2Workshop.Failure("无法解析 \(relativePath) 的上传 URL。")
        }

        let bodyData: Data
        if !block.explicitBodyData.isEmpty {
            bodyData = block.explicitBodyData
        } else if block.blockLength > 0 {
            let start = Int(block.blockOffset)
            let end = start + Int(block.blockLength)
            guard start >= 0 && end <= payload.count else {
                throw StS2Workshop.Failure("上传分块区间越界（\(relativePath)：\(start)..<\(end) / \(payload.count)）。")
            }
            bodyData = payload.subdata(in: start..<end)
        } else {
            bodyData = Data()
        }

        var request = URLRequest(url: url)
        request.httpMethod = block.httpMethodString
        for header in block.requestHeaders {
            let lower = header.name.lowercased()
            if lower == "host" || lower == "content-length" { continue }
            request.setValue(header.value, forHTTPHeaderField: header.name)
        }

        let response: URLResponse
        if bodyData.isEmpty {
            response = try await Self.transferSession.data(for: request).1
        } else {
            response = try await Self.transferSession.upload(for: request, from: bodyData).1
        }
        let status = (response as? HTTPURLResponse)?.statusCode ?? 0
        guard (200...299).contains(status) else {
            throw StS2Workshop.Failure("上传 \(relativePath) 到云端存储失败（HTTP \(status)）。")
        }
    }

    private func completeUploadBatch(batchID: UInt64, eresult: UInt32) async throws {
        let completeReq = CCloud_CompleteAppUploadBatch_Request(
            appID: StS2Workshop.appID,
            batchID: batchID,
            batchEResult: eresult
        )
        let (res, _) = try await steam.workshopCall(.cloudCompleteAppUploadBatch, timeout: 25) { _ in
            completeReq.serialize()
        }
        if eresult == 1 {
            try Self.check(res, context: "结束 Steam 云端上传批次")
        }
    }

    private static func check(_ eresult: Int32, context: String) throws {
        guard eresult == 1 || eresult == 0 else {
            let detail: String
            switch eresult {
            case 2: detail = "Steam 云端暂时不可用，请稍后重试。"
            case 8: detail = "请求参数无效（请尝试重新刷新云存档列表）。"
            case 9: detail = "云端未找到目标存档文件。"
            case 15: detail = "当前账号无权访问此应用的 Steam 云存档。"
            case 16: detail = "Steam 云端响应超时，请稍后重试。"
            case 25: detail = "Steam 云存档配额或并发批次已达上限，请稍后再试。"
            case 84: detail = "操作过于频繁，请稍候再试。"
            default: detail = "Steam 返回错误码 \(eresult)。"
            }
            throw StS2Workshop.Failure("\(context)失败：\(detail)")
        }
    }

    private func report(_ error: Error, context: String) {
        self.error = (error as? LocalizedError)?.errorDescription ?? SteamSignIn.message(error)
        SteamLog.event("[sts2-cloud] \(context) failed: \(SteamSignIn.reason(error))")
    }
}
