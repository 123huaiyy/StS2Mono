import Foundation
import SwiftUI

// MARK: - StS2 Workshop Paths, Validation & Safe Symlink Mounting

enum StS2Workshop {
    static let appID: UInt32 = 2868840 // Slay the Spire 2
    static let workshopLinkPrefix = "steam-workshop-"
    static let cacheFolderName = ".sts2compat_cache"

    struct Failure: LocalizedError {
        let errorDescription: String?
        init(_ message: String) { errorDescription = message }
    }

    static var documentsDir: URL {
        FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0]
    }

    static var modsDir: URL { documentsDir.appendingPathComponent("mods", isDirectory: true) }
    static var compatCacheDir: URL { modsDir.appendingPathComponent(cacheFolderName, isDirectory: true) }
    static var controlFileURL: URL { documentsDir.appendingPathComponent("mods_control.json") }
    static var reportFileURL: URL { documentsDir.appendingPathComponent("mods_compat_report.json") }
    static var workshopRootDir: URL { documentsDir.appendingPathComponent("steam-workshop", isDirectory: true) }

    static func steamApps(accountID: UInt64) -> URL? {
        var path = documentsDir
        for component in ["steam-workshop", String(accountID), "steamapps"] {
            path.appendPathComponent(component, isDirectory: true)
            if (try? FileManager.default.destinationOfSymbolicLink(atPath: path.path)) != nil { return nil }
        }
        return path
    }

    static func requireSafePath(_ path: URL, under root: URL) throws {
        let rootPath = root.standardizedFileURL.path
        var candidate = path.standardizedFileURL
        guard candidate.path.hasPrefix(rootPath + "/") else {
            throw Failure("无效的创意工坊文件路径。")
        }
        let fm = FileManager.default
        while candidate.path != rootPath {
            if (try? fm.destinationOfSymbolicLink(atPath: candidate.path)) != nil {
                throw Failure("创意工坊目录包含非预期软链接，请恢复为普通目录后重试。")
            }
            candidate.deleteLastPathComponent()
        }
    }

    /// Validates that a downloaded Workshop item contains at least one StS2 mod manifest (.json with "id")
    /// or .dll / .pck payload (at item root or one nested directory deep).
    static func modFolder(in item: URL) -> URL? {
        let keys: Set<URLResourceKey> = [.isDirectoryKey, .isRegularFileKey, .isSymbolicLinkKey]
        let fm = FileManager.default

        func children(_ url: URL) -> [URL]? {
            guard let attrs = try? url.resourceValues(forKeys: keys),
                  attrs.isDirectory == true, attrs.isSymbolicLink == false else { return nil }
            return try? fm.contentsOfDirectory(at: url, includingPropertiesForKeys: Array(keys), options: .skipsHiddenFiles)
        }

        func looksLikeSts2Mod(_ files: [URL]) -> Bool {
            var hasManifest = false
            var hasPayload = false
            for file in files {
                guard let attrs = try? file.resourceValues(forKeys: keys),
                      attrs.isRegularFile == true, attrs.isSymbolicLink == false else { continue }
                let ext = file.pathExtension.lowercased()
                if ext == "json",
                   let data = try? Data(contentsOf: file),
                   data.count <= 256 * 1024,
                   let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
                   let id = obj["id"] as? String, !id.isEmpty {
                    hasManifest = true
                } else if ext == "dll" || ext == "pck" {
                    hasPayload = true
                }
            }
            return hasManifest || hasPayload
        }

        guard let files = children(item) else { return nil }
        if looksLikeSts2Mod(files) { return item }
        let nested = files.filter { children($0).map(looksLikeSts2Mod) == true }
        return nested.count == 1 ? nested[0] : (nested.isEmpty ? nil : item)
    }

    static func publish(_ staging: URL, to folder: URL) throws {
        guard modFolder(in: staging) != nil else {
            throw Failure("此工坊物品缺少有效的《杀戮尖塔2》模组文件（.json / .dll / .pck）。")
        }
        let fm = FileManager.default
        try fm.createDirectory(at: folder.deletingLastPathComponent(), withIntermediateDirectories: true)
        if fm.fileExists(atPath: folder.path) {
            _ = try fm.replaceItemAt(folder, withItemAt: staging)
        } else {
            try fm.moveItem(at: staging, to: folder)
        }
    }

    /// Mounts all downloaded Workshop items for the verified account as relative symlinks
    /// inside Documents/mods/steam-workshop-<itemID>, so both StS2 ModManager and StS2Mono's
    /// interpreter mod detection (/Documents/mods/) handle them identically to local mods.
    static func syncMountedWorkshopMods(steamApps: URL?, enabled: Bool) {
        let fm = FileManager.default
        try? fm.createDirectory(at: modsDir, withIntermediateDirectories: true)

        var wanted: [String: URL] = [:]
        if enabled, let steamApps {
            let record = SteamWorkshopRecord.read(appID: appID, steamApps: steamApps)
            for itemID in record.installed.keys.sorted() {
                let folder = SteamWorkshopRecord.itemFolder(appID: appID, itemID: itemID, steamApps: steamApps)
                guard (try? requireSafePath(folder, under: steamApps)) != nil,
                      let content = modFolder(in: folder) else { continue }
                wanted[workshopLinkPrefix + String(itemID)] = content
            }
        }

        let existing = (try? fm.contentsOfDirectory(at: modsDir, includingPropertiesForKeys: nil)) ?? []
        for entry in existing {
            let name = entry.lastPathComponent
            guard name.hasPrefix(workshopLinkPrefix),
                  UInt64(name.dropFirst(workshopLinkPrefix.count)) != nil,
                  let target = try? fm.destinationOfSymbolicLink(atPath: entry.path),
                  target.hasPrefix("../steam-workshop/") else { continue }

            if let dest = wanted[name],
               entry.resolvingSymlinksInPath().path == dest.resolvingSymlinksInPath().path {
                wanted[name] = nil
            } else {
                try? fm.removeItem(at: entry)
            }
        }

        for (name, content) in wanted {
            let link = modsDir.appendingPathComponent(name)
            if fm.fileExists(atPath: link.path) || (try? fm.destinationOfSymbolicLink(atPath: link.path)) != nil {
                continue
            }
            let from = modsDir.resolvingSymlinksInPath().pathComponents
            let to = content.resolvingSymlinksInPath().pathComponents
            let shared = zip(from, to).prefix(while: { $0.0 == $0.1 }).count
            let relative = (Array(repeating: "..", count: from.count - shared) + to.dropFirst(shared)).joined(separator: "/")
            try? fm.createSymbolicLink(atPath: link.path, withDestinationPath: relative)
        }
    }

    /// Boot-time sync: finds the last verified account's Workshop directory and refreshes symlinks
    /// cleanly (never touches network; strictly obeys mods_control.json workshopEnabled).
    static func syncAtStartup() {
        let control = ModControlIO.load()
        guard control.workshopEnabled,
              let accountID = UserDefaults.standard.object(forKey: "sts2mono.workshop.verifiedAccountID") as? UInt64,
              accountID != 0,
              let steamApps = steamApps(accountID: accountID),
              FileManager.default.fileExists(atPath: steamApps.path) else {
            syncMountedWorkshopMods(steamApps: nil, enabled: false)
            return
        }
        syncMountedWorkshopMods(steamApps: steamApps, enabled: true)
    }
}

// MARK: - Shared JSON Schema with C# ModControlStore

struct QuarantinedModRecord: Codable, Equatable {
    var reason: String
    var phase: String
    var timestamp: Int64
}

struct ModControlJSON: Codable, Equatable {
    var autoCompatEnabled: Bool = true
    var workshopEnabled: Bool = true
    var userAuthorizedMods: Bool = false
    var disabledModIds: [String] = []
    var quarantined: [String: QuarantinedModRecord] = [:]
}

struct ModCompatEntryJSON: Codable, Equatable {
    var id: String = ""
    var name: String = ""
    var version: String = ""
    var minGameVersion: String = ""
    var source: String = "local"
    var path: String = ""
    var status: String = "pending"
    var summary: String = ""
    var rewrites: Int = 0
    var actions: [String] = []
    var warnings: [String] = []
    var errors: [String] = []
}

struct ModCompatReportJSON: Codable {
    var gameVersion: String = "v0.114.0"
    var engineVersion: Int = 4
    var updatedAt: Int64 = 0
    var mods: [String: ModCompatEntryJSON] = [:]
}

enum ModControlIO {
    static func load() -> ModControlJSON {
        guard let data = try? Data(contentsOf: StS2Workshop.controlFileURL),
              let decoded = try? JSONDecoder().decode(ModControlJSON.self, from: data) else {
            return ModControlJSON()
        }
        return decoded
    }

    static func save(_ config: ModControlJSON) {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        guard let data = try? encoder.encode(config) else { return }
        try? data.write(to: StS2Workshop.controlFileURL, options: .atomic)
    }

    static func loadReport() -> ModCompatReportJSON {
        guard let data = try? Data(contentsOf: StS2Workshop.reportFileURL),
              let decoded = try? JSONDecoder().decode(ModCompatReportJSON.self, from: data) else {
            return ModCompatReportJSON()
        }
        return decoded
    }
}

// MARK: - Steam Session & Strict Ownership Gate (AppID 2868840)

@MainActor
final class StS2SteamAccount: ObservableObject {
    static let shared = StS2SteamAccount()

    @Published private(set) var signedIn: Bool = false
    @Published private(set) var verifiedAccount: (name: String, id: UInt64)?
    @Published private(set) var checkingLicense: Bool = false
    @Published var licenseError: String?

    private let session = SteamSession()
    private lazy var fetcher = SteamLibraryFetcher(session: session)
    private lazy var downloader = DepotDownloader(session: session)
    private var observer: NSObjectProtocol?

    var workshopSteamApps: URL? {
        guard let acc = verifiedAccount, acc.name == SteamSignIn.accountName else { return nil }
        return StS2Workshop.steamApps(accountID: acc.id)
    }

    var workshopReady: Bool { signedIn && workshopSteamApps != nil }
    var workshopAccountID: UInt32 { UInt32(truncatingIfNeeded: session.steamID) }
    var cellID: UInt32 { session.cellID }

    init() {
        signedIn = SteamSignIn.isSignedIn
        observer = NotificationCenter.default.addObserver(forName: SteamSignIn.didChange, object: nil, queue: .main) { [weak self] _ in
            Task { @MainActor in self?.handleSignInChanged() }
        }
    }

    private func handleSignInChanged() {
        let now = SteamSignIn.isSignedIn
        if verifiedAccount?.name != SteamSignIn.accountName {
            disconnect()
        }
        signedIn = now
        if !now {
            session.logoff()
            UserDefaults.standard.removeObject(forKey: "sts2mono.workshop.verifiedAccountID")
            StS2Workshop.syncMountedWorkshopMods(steamApps: nil, enabled: false)
        }
    }

    func disconnect() {
        verifiedAccount = nil
        licenseError = nil
        StS2WorkshopModel.shared.clearState()
        StS2CloudSyncModel.shared.clearState()
    }

    func authorizeSlayTheSpire2() async {
        guard !checkingLicense else { return }
        guard signedIn, let name = SteamSignIn.accountName else {
            licenseError = "请先登录拥有正版《杀戮尖塔2》的 Steam 账号。"
            return
        }
        if workshopSteamApps != nil { return }

        checkingLicense = true
        licenseError = nil
        defer { checkingLicense = false }

        do {
            try await session.ensureConnected()
            let steamID = session.steamID
            guard steamID != 0, session.accountName == name else { throw SteamError.disconnected }
            let packages = try await session.awaitPersonalLicenseList()
            let ownsGame = try await fetcher.includesApp(StS2Workshop.appID, in: packages)
            try Task.checkCancellation()
            guard name == SteamSignIn.accountName, steamID == session.steamID else {
                throw SteamError.disconnected
            }
            guard ownsGame else {
                throw StS2Workshop.Failure("Steam 未返回此账号持有《杀戮尖塔2》（AppID 2868840）的正版许可。仅拥有正版游戏的账号可接入创意工坊。")
            }
            verifiedAccount = (name, steamID)
            UserDefaults.standard.set(steamID, forKey: "sts2mono.workshop.verifiedAccountID")
            let control = ModControlIO.load()
            StS2Workshop.syncMountedWorkshopMods(steamApps: workshopSteamApps, enabled: control.workshopEnabled)
            StS2ModManagerModel.shared.reload()
            SteamLog.event("[sts2-workshop] verified license for app=\(StS2Workshop.appID)")
        } catch is CancellationError {
        } catch {
            licenseError = (error as? LocalizedError)?.errorDescription ?? SteamSignIn.message(error)
            SteamLog.event("[sts2-workshop] license verification failed: \(SteamSignIn.reason(error))")
        }
    }

    func workshopCall(_ method: SteamServiceMethod, timeout: TimeInterval = 20,
                      body: (UInt64) -> Data) async throws -> (eresult: Int32, body: Data) {
        guard workshopReady else { throw StS2Workshop.Failure("请先验证拥有《杀戮尖塔2》正版许可的 Steam 账号。") }
        try await session.ensureConnected()
        return try await session.callServiceMethodWithResult(method: method, body: body(session.steamID), timeout: timeout)
    }

    func downloadWorkshopItem(itemID: UInt64, manifestGID: UInt64, into folder: URL, journalDir: URL,
                              progress: @escaping (SteamDownloadProgress) -> Void) async throws -> UInt64 {
        guard workshopReady else { throw StS2Workshop.Failure("请先验证拥有《杀戮尖塔2》正版许可的 Steam 账号。") }
        try await session.ensureConnected()
        return try await downloader.installWorkshopItem(
            appID: StS2Workshop.appID, itemID: itemID, manifestGID: manifestGID,
            into: folder, journalDir: journalDir, progress: progress)
    }
}

// MARK: - Workshop Download & Subscription Model

struct ResolvedWorkshopDependencies: Equatable, Sendable {
    var orderedIDs: [UInt64] = []
    var directIDs: Set<UInt64> = []
    var items: [UInt64: SteamWorkshopItem] = [:]
}

enum WorkshopIDLookupResult: Equatable, Sendable {
    case found(SteamWorkshopItem)
    case wrongApp(appID: UInt32, title: String)
    case notFound
}

private struct PublicWorkshopMetadata: Sendable {
    var previewURL: String = ""
    var creator: UInt64 = 0
    var appID: UInt32 = 0
}

@MainActor
final class StS2WorkshopModel: ObservableObject {
    static let shared = StS2WorkshopModel()

    enum Job: Equatable {
        case queued
        case active(SteamDownloadProgress)
        case failed(String)
    }

    @Published private(set) var subscribed: [SteamWorkshopItem]?
    @Published private(set) var unsubscribedInstalled: [SteamWorkshopItem] = []
    @Published private(set) var record = SteamWorkshopRecord(appID: StS2Workshop.appID)
    @Published private(set) var loading = false
    @Published private(set) var jobs: [UInt64: Job] = [:]
    @Published private(set) var changing = Set<UInt64>()
    @Published private(set) var previewURLCache: [UInt64: String] = [:]
    @Published var error: String?

    private static let previewCacheDefaultsKey = "sts2mono.workshop.previewURLCache"
    private static let workshopURLIDRegex = try? NSRegularExpression(
        pattern: #"(?:[?&]id=|filedetails/comments/|steam-workshop-)(\d{6,14})"#,
        options: [.caseInsensitive]
    )

    private var queue: [SteamWorkshopItem] = []
    private var worker: Task<Void, Never>?
    private var current: UInt64?
    private var attemptedPreviewIDs = Set<UInt64>()
    private var inFlightPreviewIDs = Set<UInt64>()
    private var steam: StS2SteamAccount { StS2SteamAccount.shared }

    private init() {
        if let stored = UserDefaults.standard.dictionary(forKey: Self.previewCacheDefaultsKey) as? [String: String] {
            var map: [UInt64: String] = [:]
            for (k, v) in stored {
                if let id = UInt64(k), !v.isEmpty {
                    map[id] = Self.normalizeHTTPS(v)
                }
            }
            previewURLCache = map
        }
    }

    static func extractWorkshopIDQuery(_ raw: String) -> UInt64? {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return nil }
        if trimmed.count >= 6 && trimmed.count <= 14 && trimmed.allSatisfy({ $0.isASCII && $0.isNumber }),
           let id = UInt64(trimmed), id >= 100_000 {
            return id
        }
        if let regex = workshopURLIDRegex,
           let match = regex.firstMatch(in: trimmed, range: NSRange(trimmed.startIndex..., in: trimmed)),
           let range = Range(match.range(at: 1), in: trimmed),
           let id = UInt64(trimmed[range]), id >= 100_000 {
            return id
        }
        return nil
    }

    private nonisolated static func normalizeHTTPS(_ raw: String) -> String {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        if trimmed.hasPrefix("http://") {
            return "https://" + trimmed.dropFirst("http://".count)
        }
        return trimmed
    }

    func previewURL(for id: UInt64) -> URL? {
        if let live = cachedItem(id: id)?.normalizedPreviewURL {
            return live
        }
        if let cached = previewURLCache[id], !cached.isEmpty {
            return URL(string: Self.normalizeHTTPS(cached))
        }
        return nil
    }

    func recordPreviewURLs(_ items: [SteamWorkshopItem]) {
        var changed = false
        for item in items where item.id != 0 {
            let normalized = Self.normalizeHTTPS(item.previewURL)
            guard !normalized.isEmpty else { continue }
            if previewURLCache[item.id] != normalized {
                previewURLCache[item.id] = normalized
                changed = true
            }
        }
        if changed {
            persistPreviewURLCache()
        }
    }

    private func persistPreviewURLCache() {
        var out: [String: String] = [:]
        out.reserveCapacity(min(previewURLCache.count, 500))
        for (id, url) in previewURLCache.prefix(500) {
            out[String(id)] = url
        }
        UserDefaults.standard.set(out, forKey: Self.previewCacheDefaultsKey)
    }

    func resetPreviewFetchAttempts() {
        attemptedPreviewIDs.removeAll()
    }

    func ensurePreviewURLs(for ids: [UInt64]) async {
        let missing = Array(Set(ids)).filter { id in
            id != 0
                && previewURL(for: id) == nil
                && !attemptedPreviewIDs.contains(id)
                && !inFlightPreviewIDs.contains(id)
        }
        guard !missing.isEmpty else { return }
        for id in missing { inFlightPreviewIDs.insert(id) }
        defer {
            for id in missing { inFlightPreviewIDs.remove(id) }
        }

        if steam.workshopReady {
            if let fetched = try? await details(ids: missing, full: false) {
                for item in fetched where item.previewURL.isEmpty {
                    attemptedPreviewIDs.insert(item.id)
                }
            }
        }

        let stillMissing = missing.filter { previewURL(for: $0) == nil && !attemptedPreviewIDs.contains($0) }
        guard !stillMissing.isEmpty else { return }

        let meta = await Self.fetchPublicPublishedFileMetadata(ids: stillMissing)
        var changed = false
        for (id, info) in meta {
            let normalized = Self.normalizeHTTPS(info.previewURL)
            if normalized.isEmpty {
                attemptedPreviewIDs.insert(id)
                continue
            }
            if previewURLCache[id] != normalized {
                previewURLCache[id] = normalized
                changed = true
            }
        }
        if changed {
            persistPreviewURLCache()
        }
    }

    func lookupByID(_ id: UInt64) async throws -> WorkshopIDLookupResult {
        let response = try await steam.workshopCall(.workshopGetDetails) { _ in
            SteamWorkshopRequests.details(appID: StS2Workshop.appID, ids: [id], full: true)
        }
        try Self.check(response.eresult)
        let result = try SteamWorkshopRequests.page(response.body, itemsField: 1, totalField: nil)
        guard let found = result.items.first(where: { $0.id == id }), found.result == 1 else {
            return .notFound
        }
        if found.appID != 0 && found.appID != StS2Workshop.appID {
            return .wrongApp(appID: found.appID, title: found.title)
        }
        recordPreviewURLs([found])
        return .found(found)
    }

    func fetchComments(for item: SteamWorkshopItem, start: Int = 0, count: Int = 15) async throws -> SteamWorkshopCommentPage {
        var creator = item.creator
        if creator == 0 {
            creator = cachedItem(id: item.id)?.creator ?? 0
        }
        if creator == 0 {
            let meta = await Self.fetchPublicPublishedFileMetadata(ids: [item.id])
            creator = meta[item.id]?.creator ?? 0
        }

        let clampedStart = max(0, start)
        let clampedCount = max(1, min(count, 50))
        if creator != 0,
           let renderURL = URL(string: "https://steamcommunity.com/comment/PublishedFile_Public/render/\(creator)/\(item.id)/?start=\(clampedStart)&count=\(clampedCount)") {
            var request = URLRequest(url: renderURL)
            request.timeoutInterval = 15
            request.setValue("Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Mobile/15E148 Safari/604.1", forHTTPHeaderField: "User-Agent")
            request.setValue("zh-CN,zh;q=0.9,en;q=0.8", forHTTPHeaderField: "Accept-Language")
            request.setValue("application/json, text/javascript, */*; q=0.01", forHTTPHeaderField: "Accept")
            if let (data, response) = try? await URLSession.shared.data(for: request),
               let status = (response as? HTTPURLResponse)?.statusCode,
               (200...299).contains(status),
               let parsed = SteamWorkshopCommentsParser.parseRenderResponse(data) {
                return parsed
            }
        }

        if clampedStart == 0, let fallbackURL = item.commentsURL {
            var request = URLRequest(url: fallbackURL)
            request.timeoutInterval = 15
            request.setValue("Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Mobile/15E148 Safari/604.1", forHTTPHeaderField: "User-Agent")
            request.setValue("zh-CN,zh;q=0.9,en;q=0.8", forHTTPHeaderField: "Accept-Language")
            let (data, response) = try await URLSession.shared.data(for: request)
            if let status = (response as? HTTPURLResponse)?.statusCode, (200...299).contains(status) {
                let html = String(decoding: data, as: UTF8.self)
                if html.contains("commentthread_comment") || html.contains("commentthread_area") {
                    return SteamWorkshopCommentsParser.parseFullPageHTML(html)
                }
            }
        }

        throw StS2Workshop.Failure("暂时无法直连 Steam 社区评论区（网络受限或超时），请稍后重试或在 Safari 中查看。")
    }

    private nonisolated static func fetchPublicPublishedFileMetadata(ids: [UInt64]) async -> [UInt64: PublicWorkshopMetadata] {
        guard !ids.isEmpty,
              let url = URL(string: "https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/") else {
            return [:]
        }
        var results: [UInt64: PublicWorkshopMetadata] = [:]
        for start in stride(from: 0, to: ids.count, by: 50) {
            if Task.isCancelled { break }
            let batch = Array(ids[start...].prefix(50))
            var parts = ["itemcount=\(batch.count)"]
            for (index, id) in batch.enumerated() {
                parts.append("publishedfileids%5B\(index)%5D=\(id)")
            }
            var request = URLRequest(url: url)
            request.httpMethod = "POST"
            request.timeoutInterval = 12
            request.setValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type")
            request.httpBody = Data(parts.joined(separator: "&").utf8)

            guard let (data, response) = try? await URLSession.shared.data(for: request),
                  let status = (response as? HTTPURLResponse)?.statusCode,
                  (200...299).contains(status),
                  let root = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
                  let resp = root["response"] as? [String: Any],
                  let list = resp["publishedfiledetails"] as? [[String: Any]] else {
                continue
            }

            for entry in list {
                let idStr = entry["publishedfileid"] as? String ?? ""
                let id = UInt64(idStr) ?? (entry["publishedfileid"] as? NSNumber)?.uint64Value ?? 0
                guard id != 0 else { continue }
                let preview = entry["preview_url"] as? String ?? ""
                let creatorStr = entry["creator"] as? String ?? ""
                let creator = UInt64(creatorStr) ?? (entry["creator"] as? NSNumber)?.uint64Value ?? 0
                let appID = (entry["consumer_app_id"] as? NSNumber)?.uint32Value ?? 0
                results[id] = PublicWorkshopMetadata(
                    previewURL: normalizeHTTPS(preview),
                    creator: creator,
                    appID: appID
                )
            }
        }
        return results
    }

    func clearState() {
        stopAll()
        subscribed = nil
        unsubscribedInstalled = []
        record = SteamWorkshopRecord(appID: StS2Workshop.appID)
        error = nil
    }

    func stopAll() {
        for item in queue { jobs[item.id] = nil }
        queue.removeAll()
        worker?.cancel()
        worker = nil
    }

    func reloadRecord() async {
        guard let steamApps = steam.workshopSteamApps else {
            record = SteamWorkshopRecord(appID: StS2Workshop.appID)
            return
        }
        let loaded = await Task.detached(priority: .utility) {
            SteamWorkshopRecord.read(appID: StS2Workshop.appID, steamApps: steamApps)
        }.value
        if steam.workshopSteamApps == steamApps {
            record = loaded
        }
    }

    func isOnDisk(_ item: SteamWorkshopItem) -> Bool {
        isOnDiskID(item.id)
    }

    func isOnDiskID(_ id: UInt64) -> Bool {
        guard let steamApps = steam.workshopSteamApps else { return false }
        return record.isOnDisk(id, steamApps: steamApps)
    }

    func isSubscribed(_ item: SteamWorkshopItem) -> Bool {
        isSubscribedID(item.id)
    }

    func isSubscribedID(_ id: UInt64) -> Bool {
        subscribed?.contains(where: { $0.id == id }) ?? false
    }

    func ensureSubscribedLoaded() async {
        guard steam.workshopReady else { return }
        if subscribed == nil && !loading {
            await refresh()
        }
    }

    func cachedItem(id: UInt64) -> SteamWorkshopItem? {
        if let hit = subscribed?.first(where: { $0.id == id }) { return hit }
        if let hit = unsubscribedInstalled.first(where: { $0.id == id }) { return hit }
        return nil
    }

    /// Resolves direct prerequisites (and transitive prerequisites for non-collection mods)
    /// in breadth-first order so the UI can show installable dependencies and detect already-subscribed ones.
    func resolveDependencies(for root: SteamWorkshopItem, maxDepth: Int = 3, maxCount: Int = 50) async throws -> ResolvedWorkshopDependencies {
        guard let direct = root.childIDs, !direct.isEmpty else {
            return ResolvedWorkshopDependencies()
        }
        let depthLimit = root.isCollection ? 1 : max(1, maxDepth)
        var resolved = ResolvedWorkshopDependencies()
        resolved.directIDs = Set(direct)
        var visited: Set<UInt64> = [0, root.id]
        var wave: [UInt64] = direct.filter { visited.insert($0).inserted }
        var depth = 1

        while !wave.isEmpty && depth <= depthLimit && resolved.orderedIDs.count < maxCount {
            try Task.checkCancellation()
            let remaining = maxCount - resolved.orderedIDs.count
            let batch = Array(wave.prefix(remaining))
            resolved.orderedIDs.append(contentsOf: batch)

            let fetched = try await details(ids: batch, full: depth < depthLimit)
            for dep in fetched {
                resolved.items[dep.id] = dep
            }

            if depth >= depthLimit || resolved.orderedIDs.count >= maxCount {
                break
            }

            var nextWave: [UInt64] = []
            for id in batch {
                guard let dep = resolved.items[id], !dep.isCollection, let subIDs = dep.childIDs else { continue }
                for subID in subIDs where visited.insert(subID).inserted {
                    nextWave.append(subID)
                }
            }
            wave = nextWave
            depth += 1
        }
        return resolved
    }

    func subscribeAndDownloadAll(_ items: [SteamWorkshopItem]) async {
        var seen = Set<UInt64>()
        for item in items where seen.insert(item.id).inserted {
            guard item.downloadable else { continue }
            if !isSubscribed(item) {
                await subscribe(item)
            } else if !isOnDisk(item) || record.needsUpdate(item) {
                download(item)
            }
        }
    }

    var pending: [SteamWorkshopItem] {
        (subscribed ?? []).filter { $0.downloadable && (!isOnDisk($0) || record.needsUpdate($0)) }
    }

    func refresh() async {
        await reloadRecord()
        guard steam.workshopReady, !loading else { return }
        let location = steam.workshopSteamApps
        loading = true
        defer { loading = false }

        do {
            var items: [SteamWorkshopItem] = []
            var page: UInt32 = 1
            while page <= 10 {
                let response = try await steam.workshopCall(.workshopGetUserFiles) {
                    SteamWorkshopRequests.subscribed(steamID: $0, appID: StS2Workshop.appID, page: page)
                }
                try Self.check(response.eresult)
                let result = try SteamWorkshopRequests.page(response.body, itemsField: 3)
                let known = Set(items.map(\.id))
                items += result.items.filter { !known.contains($0.id) }
                if result.items.count < Int(SteamWorkshopRequests.subscribedPageSize) || items.count >= result.total { break }
                page += 1
            }
            guard steam.workshopSteamApps == location else { return }
            subscribed = items
            recordPreviewURLs(items)
            let subscribedIDs = Set(items.map(\.id))
            let others = record.installed.keys.filter { !subscribedIDs.contains($0) }.sorted()
            if others.isEmpty {
                unsubscribedInstalled = []
            } else {
                let response = try await steam.workshopCall(.workshopGetDetails) { _ in
                    SteamWorkshopRequests.details(appID: StS2Workshop.appID, ids: Array(others))
                }
                let found = (try? SteamWorkshopRequests.page(response.body, itemsField: 1, totalField: nil).items) ?? []
                recordPreviewURLs(found)
                unsubscribedInstalled = others.map { id in
                    found.first(where: { $0.id == id }) ?? SteamWorkshopItem(id: id, appID: StS2Workshop.appID, title: "工坊模组 \(id)")
                }
            }
            SteamLog.event("[sts2-workshop] subscribed=\(items.count) installed=\(record.installed.count)")
        } catch {
            report(error, context: "list")
        }
    }

    func browse(order: SteamWorkshopRequests.Order, text: String, page: UInt32) async throws -> SteamWorkshopPage {
        let response = try await steam.workshopCall(.workshopQueryFiles) { _ in
            SteamWorkshopRequests.query(appID: StS2Workshop.appID, order: order, text: text, page: page)
        }
        try Self.check(response.eresult)
        let result = try SteamWorkshopRequests.page(response.body, itemsField: 2)
        recordPreviewURLs(result.items)
        return result
    }

    func details(ids: [UInt64], full: Bool = false) async throws -> [SteamWorkshopItem] {
        var items: [SteamWorkshopItem] = []
        for start in stride(from: 0, to: ids.count, by: 100) {
            try Task.checkCancellation()
            let batch = Array(ids[start...].prefix(100))
            let response = try await steam.workshopCall(.workshopGetDetails) { _ in
                SteamWorkshopRequests.details(appID: StS2Workshop.appID, ids: batch, full: full)
            }
            try Self.check(response.eresult)
            let result = try SteamWorkshopRequests.page(response.body, itemsField: 1, totalField: nil)
            items += result.items.filter { $0.result == 1 && !$0.banned && $0.appID == StS2Workshop.appID && batch.contains($0.id) }
        }
        recordPreviewURLs(items)
        return items
    }

    func subscribe(_ item: SteamWorkshopItem) async {
        guard !changing.contains(item.id) else { return }
        changing.insert(item.id)
        defer { changing.remove(item.id) }
        do {
            let response = try await steam.workshopCall(.workshopSubscribe) { _ in
                SteamWorkshopRequests.subscription(itemID: item.id, appID: StS2Workshop.appID)
            }
            try Self.check(response.eresult)
            recordPreviewURLs([item])
            if !isSubscribed(item) {
                var list = subscribed ?? []
                list.insert(item, at: 0)
                subscribed = list
            }
            unsubscribedInstalled.removeAll { $0.id == item.id }
            download(item)
        } catch {
            report(error, context: "subscribe")
        }
    }

    func unsubscribe(_ item: SteamWorkshopItem, remove: Bool) async {
        guard !changing.contains(item.id) else { return }
        changing.insert(item.id)
        defer { changing.remove(item.id) }
        do {
            let response = try await steam.workshopCall(.workshopUnsubscribe) { _ in
                SteamWorkshopRequests.subscription(itemID: item.id, appID: StS2Workshop.appID)
            }
            try Self.check(response.eresult)
            subscribed?.removeAll { $0.id == item.id }
            if remove {
                await self.remove(item)
            } else if isOnDisk(item) {
                unsubscribedInstalled.append(item)
            }
        } catch {
            report(error, context: "unsubscribe")
        }
    }

    func remove(_ item: SteamWorkshopItem) async {
        guard let steamApps = steam.workshopSteamApps else { return }
        cancel(item.id)
        do {
            let folder = SteamWorkshopRecord.itemFolder(appID: StS2Workshop.appID, itemID: item.id, steamApps: steamApps)
            let journal = SteamWorkshopRecord.journalFolder(appID: StS2Workshop.appID, itemID: item.id, steamApps: steamApps)
            try StS2Workshop.requireSafePath(folder, under: steamApps)
            try StS2Workshop.requireSafePath(journal, under: steamApps)
            try await Task.detached(priority: .userInitiated) {
                try? FileManager.default.removeItem(at: folder)
                try? FileManager.default.removeItem(at: journal)
                var rec = SteamWorkshopRecord.read(appID: StS2Workshop.appID, steamApps: steamApps)
                rec.entries[item.id] = nil
                try rec.write(steamApps: steamApps)
            }.value
            unsubscribedInstalled.removeAll { $0.id == item.id }
            let control = ModControlIO.load()
            StS2Workshop.syncMountedWorkshopMods(steamApps: steamApps, enabled: control.workshopEnabled)
            StS2ModManagerModel.shared.reload()
        } catch {
            report(error, context: "remove")
        }
        await reloadRecord()
    }

    func download(_ item: SteamWorkshopItem) {
        guard item.downloadable, steam.workshopSteamApps != nil else { return }
        if case .active = jobs[item.id] { return }
        if jobs[item.id] == .queued { return }
        var copy = item
        copy.appID = StS2Workshop.appID
        jobs[item.id] = .queued
        queue.append(copy)
        runQueue()
    }

    func downloadAll() {
        for item in pending { download(item) }
    }

    func cancel(_ itemID: UInt64) {
        queue.removeAll { $0.id == itemID }
        jobs[itemID] = nil
        if current == itemID { worker?.cancel() }
    }

    private func runQueue() {
        guard worker == nil else { return }
        worker = Task { [weak self] in
            while let self, !Task.isCancelled, !self.queue.isEmpty {
                let item = self.queue.removeFirst()
                self.current = item.id
                await self.run(item)
                self.current = nil
            }
            self?.worker = nil
            if let self, !self.queue.isEmpty { self.runQueue() }
        }
    }

    private func run(_ item: SteamWorkshopItem) async {
        guard let steamApps = steam.workshopSteamApps else { jobs[item.id] = nil; return }
        jobs[item.id] = .active(SteamDownloadProgress())
        let folder = SteamWorkshopRecord.itemFolder(appID: StS2Workshop.appID, itemID: item.id, steamApps: steamApps)
        let journalRoot = SteamWorkshopRecord.journalFolder(appID: StS2Workshop.appID, itemID: item.id, steamApps: steamApps)
        let journal = journalRoot.appendingPathComponent("journal-\(item.content)-\(item.timeUpdated)")
        let staging = journalRoot.appendingPathComponent("files-\(item.content)-\(item.timeUpdated)")
        do {
            for p in [journal, staging, folder, SteamWorkshopRecord.url(appID: StS2Workshop.appID, steamApps: steamApps)] {
                try StS2Workshop.requireSafePath(p, under: steamApps)
            }
            let size: UInt64
            if item.content != 0 && item.fileURL.isEmpty {
                size = try await steam.downloadWorkshopItem(itemID: item.id, manifestGID: item.content, into: staging, journalDir: journal) { [weak self] progress in
                    Task { @MainActor in
                        if case .active = self?.jobs[item.id] { self?.jobs[item.id] = .active(progress) }
                    }
                }
            } else {
                size = try await Self.downloadLegacyFile(item, into: staging)
            }
            try Task.checkCancellation()
            try StS2Workshop.publish(staging, to: folder)
            let accountID = steam.workshopAccountID
            try await Task.detached(priority: .userInitiated) {
                var rec = SteamWorkshopRecord.read(appID: StS2Workshop.appID, steamApps: steamApps)
                var entry = rec.entries[item.id] ?? SteamWorkshopRecord.Entry()
                entry.installed = true
                entry.size = size
                entry.manifest = item.content
                entry.timeUpdated = item.timeUpdated
                entry.timeTouched = UInt32(Date().timeIntervalSince1970)
                if entry.subscribedBy == 0 { entry.subscribedBy = accountID }
                rec.entries[item.id] = entry
                try rec.write(steamApps: steamApps)
            }.value

            // Auto-mount symlink and authorize mod loading so user can manage & play immediately.
            var control = ModControlIO.load()
            control.userAuthorizedMods = true
            ModControlIO.save(control)
            StS2Workshop.syncMountedWorkshopMods(steamApps: steamApps, enabled: control.workshopEnabled)
            StS2ModManagerModel.shared.reload()
            StS2ModManagerModel.shared.hasPendingRestart = true

            jobs[item.id] = nil
            SteamLog.event("[sts2-workshop] installed item=\(item.id) bytes=\(size)")
        } catch is CancellationError {
            jobs[item.id] = nil
        } catch {
            if Task.isCancelled { jobs[item.id] = nil; return }
            jobs[item.id] = .failed((error as? LocalizedError)?.errorDescription ?? SteamSignIn.message(error))
            SteamLog.event("[sts2-workshop] download failed item=\(item.id) reason=\(SteamSignIn.reason(error))")
        }
        await reloadRecord()
    }

    private nonisolated static func downloadLegacyFile(_ item: SteamWorkshopItem, into folder: URL) async throws -> UInt64 {
        var text = item.fileURL
        if text.hasPrefix("http://") { text = "https://" + text.dropFirst("http://".count) }
        guard let url = URL(string: text), url.scheme == "https", let host = url.host?.lowercased(),
              host.hasSuffix(".steamusercontent.com") || host.hasSuffix(".steamstatic.com")
                || host.hasSuffix(".steampowered.com") || host.hasSuffix(".akamaihd.net") else {
            throw SteamError.chunkDownloadFailed("Steam 未返回可用的下载地址。")
        }
        let (temporary, response) = try await URLSession.shared.download(from: url)
        defer { try? FileManager.default.removeItem(at: temporary) }
        guard let status = (response as? HTTPURLResponse)?.statusCode, (200...299).contains(status) else {
            throw SteamError.chunkDownloadFailed("下载失败（HTTP \((response as? HTTPURLResponse)?.statusCode ?? 0)）。")
        }
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let target = folder.appendingPathComponent(SteamWorkshopRecord.legacyFileName(item))
        try? FileManager.default.removeItem(at: target)
        try FileManager.default.moveItem(at: temporary, to: target)
        let size = (try? target.resourceValues(forKeys: [.fileSizeKey]).fileSize) ?? 0
        return UInt64(max(size, 0))
    }

    struct Refused: LocalizedError {
        let eresult: Int32
        var errorDescription: String? {
            switch eresult {
            case 2: return "Steam 暂时无法处理该请求，请稍后重试。"
            case 9: return "找不到该工坊模组，可能已被作者删除。"
            case 15: return "Steam 拒绝访问：当前账号无权获取该内容。"
            case 25: return "Steam 订阅数量已达上限。"
            case 84: return "请求过于频繁，请稍候再试。"
            default: return "Steam 拒绝了请求（错误码 \(eresult)）。"
            }
        }
    }

    private static func check(_ eresult: Int32) throws {
        guard eresult == 1 || eresult == 0 else { throw Refused(eresult: eresult) }
    }

    private func report(_ error: Error, context: String) {
        self.error = (error as? LocalizedError)?.errorDescription ?? SteamSignIn.message(error)
        SteamLog.event("[sts2-workshop] \(context) failed: \(SteamSignIn.reason(error))")
    }
}

// MARK: - Local + Workshop Unified Mod Manager Model

struct DiscoveredMod: Identifiable, Hashable {
    var id: String
    var name: String
    var author: String
    var version: String
    var minGameVersion: String
    var description: String
    var hasDll: Bool
    var hasPck: Bool
    var isWorkshop: Bool
    var workshopID: UInt64?
    var folderPath: String
    var localIconPath: String?

    var isRecognizedWorkshop: Bool { isWorkshop || workshopID != nil }
}

@MainActor
final class StS2ModManagerModel: ObservableObject {
    static let shared = StS2ModManagerModel()

    @Published private(set) var mods: [DiscoveredMod] = []
    @Published var control: ModControlJSON = ModControlIO.load()
    @Published private(set) var report: ModCompatReportJSON = ModControlIO.loadReport()
    @Published var hasPendingRestart = false
    @Published var statusBanner: String?

    func reload() {
        control = ModControlIO.load()
        report = ModControlIO.loadReport()
        mods = scanModsOnDisk()
    }

    func isEnabled(_ modId: String) -> Bool {
        if control.quarantined[modId] != nil { return false }
        return !control.disabledModIds.contains(where: { $0.caseInsensitiveCompare(modId) == .orderedSame })
    }

    func setEnabled(_ modId: String, enabled: Bool) {
        control.userAuthorizedMods = true
        control.disabledModIds.removeAll { $0.caseInsensitiveCompare(modId) == .orderedSame }
        if !enabled {
            control.disabledModIds.append(modId)
        } else {
            control.quarantined.removeValue(forKey: modId)
        }
        ModControlIO.save(control)
        hasPendingRestart = true
    }

    func setAutoCompat(_ enabled: Bool) {
        control.autoCompatEnabled = enabled
        ModControlIO.save(control)
        hasPendingRestart = true
    }

    func setWorkshopEnabled(_ enabled: Bool) {
        control.workshopEnabled = enabled
        ModControlIO.save(control)
        StS2Workshop.syncMountedWorkshopMods(steamApps: StS2SteamAccount.shared.workshopSteamApps, enabled: enabled)
        reload()
        hasPendingRestart = true
    }

    func clearQuarantine(_ modId: String) {
        control.quarantined.removeValue(forKey: modId)
        control.disabledModIds.removeAll { $0.caseInsensitiveCompare(modId) == .orderedSame }
        ModControlIO.save(control)
        hasPendingRestart = true
    }

    func clearCompatCache() {
        try? FileManager.default.removeItem(at: StS2Workshop.compatCacheDir)
        statusBanner = "已清空自动兼容缓存，下次启动将重新体检并适配全部模组。"
        hasPendingRestart = true
    }

    func compatInfo(for modId: String) -> ModCompatEntryJSON? {
        if let exact = report.mods[modId] { return exact }
        return report.mods.first(where: { $0.key.caseInsensitiveCompare(modId) == .orderedSame })?.value
    }

    private static func parseWorkshopIDValue(_ raw: Any?) -> UInt64? {
        if let n = raw as? UInt64, n > 0 { return n }
        if let n = raw as? Int, n > 0 { return UInt64(n) }
        if let n = raw as? NSNumber, CFGetTypeID(n) != CFBooleanGetTypeID() {
            let v = n.uint64Value
            if v > 0 { return v }
        }
        if let s = raw as? String {
            let trimmed = s.trimmingCharacters(in: .whitespacesAndNewlines)
            if let v = UInt64(trimmed), v > 0 { return v }
        }
        return nil
    }

    private static func workshopIDFromFolderName(_ name: String) -> UInt64? {
        if name.hasPrefix(StS2Workshop.workshopLinkPrefix) {
            let suffix = String(name.dropFirst(StS2Workshop.workshopLinkPrefix.count))
            if let v = UInt64(suffix), v > 0 { return v }
        }
        // PC Steam Workshop folders copied directly into Documents/mods/<PublishedFileID>
        if name.count >= 8 && name.count <= 14 && name.allSatisfy({ $0.isASCII && $0.isNumber }),
           let v = UInt64(name), v >= 10_000_000 {
            return v
        }
        return nil
    }

    private static func workshopIDFromPath(_ url: URL) -> UInt64? {
        let comps = url.standardizedFileURL.pathComponents
        if comps.count >= 4 {
            for idx in 0..<(comps.count - 3) {
                if comps[idx] == "workshop" && comps[idx + 1] == "content"
                    && comps[idx + 2] == String(StS2Workshop.appID),
                   let v = UInt64(comps[idx + 3]), v > 0 {
                    return v
                }
            }
        }
        for comp in comps.reversed() {
            if let v = workshopIDFromFolderName(comp) {
                return v
            }
        }
        return nil
    }

    private static func workshopIDFromManifest(_ json: [String: Any], folder: URL) -> UInt64? {
        let candidateKeys = [
            "workshop_id", "workshopId", "steam_workshop_id", "steamWorkshopId",
            "published_file_id", "publishedFileId", "steam_id", "workshopID"
        ]
        for key in candidateKeys {
            if let v = parseWorkshopIDValue(json[key]) { return v }
        }
        for (k, val) in json {
            let lower = k.lowercased()
            if lower == "workshop_id" || lower == "workshopid"
                || lower == "steam_workshop_id" || lower == "published_file_id" {
                if let v = parseWorkshopIDValue(val) { return v }
            }
        }
        for sidecar in [".workshop_id", "workshop_id.txt"] {
            let url = folder.appendingPathComponent(sidecar)
            if let text = try? String(contentsOf: url, encoding: .utf8),
               let v = parseWorkshopIDValue(text) {
                return v
            }
        }
        return nil
    }

    private static let allowedIconExtensions: Set<String> = ["png", "jpg", "jpeg", "webp"]
    private static let maxIconBytes = 4 * 1024 * 1024

    private static func validImagePath(_ candidate: URL, under root: URL) -> String? {
        let rootPath = root.standardizedFileURL.path
        let resolved = candidate.standardizedFileURL
        guard resolved.path.hasPrefix(rootPath + "/") else { return nil }
        guard allowedIconExtensions.contains(resolved.pathExtension.lowercased()) else { return nil }
        guard let values = try? resolved.resourceValues(forKeys: [.isRegularFileKey, .fileSizeKey]),
              values.isRegularFile == true,
              let size = values.fileSize, size > 0, size <= maxIconBytes else {
            return nil
        }
        return resolved.path
    }

    private static func findLocalIcon(in folder: URL, items: [URL], manifest: [String: Any], modID: String) -> String? {
        let manifestKeys = ["icon", "preview", "preview_image", "image", "thumbnail", "cover", "banner", "logo"]
        for key in manifestKeys {
            if let rel = manifest[key] as? String {
                let cleaned = rel.trimmingCharacters(in: .whitespacesAndNewlines)
                if !cleaned.isEmpty && !cleaned.contains("://") {
                    let candidate = folder.appendingPathComponent(cleaned)
                    if let path = validImagePath(candidate, under: folder) {
                        return path
                    }
                }
            }
        }

        let imageFiles = items.filter { allowedIconExtensions.contains($0.pathExtension.lowercased()) }
        guard !imageFiles.isEmpty else { return nil }

        let preferredStems = [
            "preview", "icon", "cover", "thumbnail", "thumb",
            "banner", "logo", "mod_icon", "modicon", "mod_preview",
            modID.lowercased()
        ]
        for stem in preferredStems {
            if let hit = imageFiles.first(where: {
                $0.deletingPathExtension().lastPathComponent.lowercased() == stem
            }), let path = validImagePath(hit, under: folder) {
                return path
            }
        }
        for hit in imageFiles.sorted(by: { $0.lastPathComponent < $1.lastPathComponent }) {
            if let path = validImagePath(hit, under: folder) {
                return path
            }
        }
        return nil
    }

    private func scanModsOnDisk() -> [DiscoveredMod] {
        let fm = FileManager.default
        let root = StS2Workshop.modsDir
        try? fm.createDirectory(at: root, withIntermediateDirectories: true)

        var found: [DiscoveredMod] = []
        var seenIds = Set<String>()

        func walk(_ dir: URL, depth: Int, isWorkshop: Bool, workshopID: UInt64?) {
            guard depth <= 4 else { return }
            let resolved = dir.resolvingSymlinksInPath()
            let detectedID = workshopID
                ?? Self.workshopIDFromFolderName(dir.lastPathComponent)
                ?? Self.workshopIDFromPath(resolved)
            let detectedWorkshop = isWorkshop || detectedID != nil
            guard let items = try? fm.contentsOfDirectory(at: resolved, includingPropertiesForKeys: [.isDirectoryKey], options: .skipsHiddenFiles) else { return }

            let dirHasDll = items.contains { $0.pathExtension.lowercased() == "dll" }
            let dirHasPck = items.contains { $0.pathExtension.lowercased() == "pck" }

            for item in items {
                let name = item.lastPathComponent
                if name == StS2Workshop.cacheFolderName || name == "__MACOSX" || name == ".git" { continue }
                if item.pathExtension.lowercased() == "json",
                   let data = try? Data(contentsOf: item),
                   data.count <= 256 * 1024,
                   let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
                   let id = json["id"] as? String, !id.isEmpty {
                    let key = id.lowercased()
                    if seenIds.insert(key).inserted {
                        let finalWorkshopID = detectedID ?? Self.workshopIDFromManifest(json, folder: resolved)
                        let finalIsWorkshop = detectedWorkshop || finalWorkshopID != nil
                        let hasDll = (json["has_dll"] as? Bool) ?? dirHasDll
                        let hasPck = (json["has_pck"] as? Bool) ?? dirHasPck
                        let localIcon = Self.findLocalIcon(in: resolved, items: items, manifest: json, modID: id)
                        found.append(DiscoveredMod(
                            id: id,
                            name: (json["name"] as? String).flatMap { $0.isEmpty ? nil : $0 } ?? id,
                            author: json["author"] as? String ?? "",
                            version: json["version"] as? String ?? "",
                            minGameVersion: json["min_game_version"] as? String ?? "",
                            description: json["description"] as? String ?? "",
                            hasDll: hasDll,
                            hasPck: hasPck,
                            isWorkshop: finalIsWorkshop,
                            workshopID: finalWorkshopID,
                            folderPath: resolved.path,
                            localIconPath: localIcon
                        ))
                    }
                }
            }

            for item in items {
                let name = item.lastPathComponent
                if name == StS2Workshop.cacheFolderName || name == "__MACOSX" || name == ".git" { continue }
                var isDir: ObjCBool = false
                if fm.fileExists(atPath: item.path, isDirectory: &isDir), isDir.boolValue {
                    let childID = detectedID ?? Self.workshopIDFromFolderName(name)
                    let childWorkshop = detectedWorkshop || name.hasPrefix(StS2Workshop.workshopLinkPrefix) || childID != nil
                    walk(item, depth: depth + 1, isWorkshop: childWorkshop, workshopID: childID)
                }
            }
        }

        walk(root, depth: 0, isWorkshop: false, workshopID: nil)
        return found.sorted {
            if $0.isRecognizedWorkshop != $1.isRecognizedWorkshop {
                return $0.isRecognizedWorkshop && !$1.isRecognizedWorkshop
            }
            return $0.name.localizedStandardCompare($1.name) == .orderedAscending
        }
    }
}
