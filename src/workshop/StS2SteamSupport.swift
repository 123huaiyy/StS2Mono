import Foundation
import Security
import SwiftUI
import UIKit

// MARK: - Bridge Logging & Config Compatibility

enum SteamLog {
    static let tracing = ProcessInfo.processInfo.environment["STS2_STEAM_TRACE"] == "1"

    static func trace(_ message: @autoclosure () -> String) {
        guard tracing else { return }
        emit("[steam-trace] " + message())
    }

    static func event(_ message: String) {
        emit(message)
    }

    private static func emit(_ line: String) {
        line.withCString { ptr in
            sts2mono_bridge_log(ptr)
        }
    }
}

enum MadeiraConfig {
    private static let prefix = "sts2mono.steam.cfg."

    static func get(_ key: String) -> String? {
        UserDefaults.standard.string(forKey: prefix + key)
    }

    static func set(_ key: String, _ value: String) {
        UserDefaults.standard.set(value, forKey: prefix + key)
    }
}

enum SteamInstallFiles {
    nonisolated static func safeRelativePath(_ name: String, folded: inout [String: String]) -> String? {
        let parts = name.replacingOccurrences(of: "\\", with: "/")
            .split(separator: "/", omittingEmptySubsequences: true)
            .map(String.init)
        guard !parts.isEmpty, parts.count <= 64, name.utf8.count < 1024,
              !parts.contains(where: {
                  $0 == "." || $0 == ".." || $0.contains(":")
                      || $0.unicodeScalars.contains(where: { $0.value < 0x20 })
              }) else { return nil }
        var built: [String] = []
        for (index, part) in parts.enumerated() {
            if index == parts.count - 1 { built.append(part); break }
            let key = (built + [part]).joined(separator: "/").lowercased()
            if let existing = folded[key] {
                built = existing.split(separator: "/").map(String.init)
            } else {
                built.append(part)
                folded[key] = built.joined(separator: "/")
            }
        }
        return built.joined(separator: "/")
    }

    nonisolated static func safeFolderName(_ name: String) -> String {
        let cleaned = name.replacingOccurrences(of: "\\", with: "/")
            .split(separator: "/").last.map(String.init) ?? ""
        guard !cleaned.isEmpty, cleaned != ".", cleaned != "..", !cleaned.contains(":"),
              !cleaned.unicodeScalars.contains(where: { $0.value < 0x20 }) else { return "app" }
        return cleaned
    }
}

extension URL {
    nonisolated var freeSpace: Int64? {
        var target = self
        let fm = FileManager.default
        while !fm.fileExists(atPath: target.path), target.path != "/" {
            target.deleteLastPathComponent()
        }
        if let values = try? target.resourceValues(forKeys: [.volumeAvailableCapacityForImportantUsageKey]),
           let important = values.volumeAvailableCapacityForImportantUsage, important > 0 {
            return important
        }
        if let values = try? target.resourceValues(forKeys: [.volumeAvailableCapacityKey]),
           let cap = values.volumeAvailableCapacity {
            return Int64(cap)
        }
        return nil
    }
}

// MARK: - Token Storage (Keychain + LiveContainer Fallback)

final class SteamTokenStore {
    private let serviceName = "sts2mono.steam.tokens"

    struct StoredTokens: Codable {
        var accountName: String
        var refreshToken: String
        var accessToken: String
        var steamID: UInt64
        var savedAt: Date
    }

    private var fallbackURL: URL {
        let docs = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0]
        return docs.appendingPathComponent(".sts2_steam_session.dat")
    }

    func saveTokens(accountName: String, refreshToken: String, accessToken: String, steamID: UInt64) {
        let tokens = StoredTokens(
            accountName: accountName,
            refreshToken: refreshToken,
            accessToken: accessToken,
            steamID: steamID,
            savedAt: Date()
        )
        guard let data = try? JSONEncoder().encode(tokens) else { return }

        deleteKeychainItem()
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: serviceName,
            kSecAttrAccount as String: "steam_tokens",
            kSecValueData as String: data,
            kSecAttrAccessible as String: kSecAttrAccessibleWhenUnlockedThisDeviceOnly,
        ]
        let status = SecItemAdd(query as CFDictionary, nil)
        if status == errSecSuccess {
            try? FileManager.default.removeItem(at: fallbackURL)
            SteamLog.trace("Tokens saved to Keychain")
            return
        }

        // Some LiveContainer signing profiles lack Keychain sharing entitlements (-34018).
        // Fall back to a container-private protected file.
        SteamLog.event("[steam-signin] keychain returned \(status); using container token file")
        do {
            try data.write(to: fallbackURL, options: [.atomic, .completeFileProtectionUntilFirstUserAuthentication])
            try? FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: fallbackURL.path)
        } catch {
            SteamLog.event("[steam-signin] fallback token write failed")
        }
    }

    func loadTokens() -> StoredTokens? {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: serviceName,
            kSecAttrAccount as String: "steam_tokens",
            kSecReturnData as String: true,
            kSecMatchLimit as String: kSecMatchLimitOne,
        ]
        var result: AnyObject?
        if SecItemCopyMatching(query as CFDictionary, &result) == errSecSuccess,
           let data = result as? Data,
           let tokens = try? JSONDecoder().decode(StoredTokens.self, from: data) {
            return tokens
        }
        if let data = try? Data(contentsOf: fallbackURL),
           let tokens = try? JSONDecoder().decode(StoredTokens.self, from: data) {
            return tokens
        }
        return nil
    }

    func clearTokens() {
        deleteKeychainItem()
        try? FileManager.default.removeItem(at: fallbackURL)
    }

    var hasTokens: Bool { loadTokens() != nil }

    private func deleteKeychainItem() {
        let query: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: serviceName,
            kSecAttrAccount as String: "steam_tokens",
        ]
        SecItemDelete(query as CFDictionary)
    }
}

// MARK: - Steam Sign-In Model & View

enum SteamSignIn {
    static let didChange = Notification.Name("StS2MonoSteamSignInDidChange")

    static var isEnabled: Bool { true }
    static var isSignedIn: Bool { credentialsForDock() != nil }
    static var accountName: String? { credentialsForDock()?.accountName }

    static func credentialsForDock() -> (accountName: String, refreshToken: String)? {
        guard let tokens = SteamTokenStore().loadTokens() else { return nil }
        return usable(accountName: tokens.accountName, refreshToken: tokens.refreshToken, now: Date())
    }

    static func signOut() {
        SteamTokenStore().clearTokens()
        SteamLog.event("[steam-signin] signed out")
        notifyChange()
    }

    static func store(accountName: String, refreshToken: String, accessToken: String) -> Bool {
        let store = SteamTokenStore()
        store.saveTokens(accountName: accountName, refreshToken: refreshToken, accessToken: accessToken, steamID: 0)
        let saved = store.loadTokens()?.refreshToken == refreshToken
        notifyChange()
        return saved
    }

    static func usable(accountName: String, refreshToken: String, now: Date) -> (accountName: String, refreshToken: String)? {
        let name = accountName.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !name.isEmpty, !refreshToken.isEmpty else { return nil }
        if let exp = expiry(of: refreshToken), exp <= now { return nil }
        return (name, refreshToken)
    }

    static func expiry(of token: String) -> Date? {
        let parts = token.split(separator: ".", omittingEmptySubsequences: false)
        guard parts.count == 3, parts[1].utf8.count <= 8192 else { return nil }
        var encoded = String(parts[1]).replacingOccurrences(of: "-", with: "+").replacingOccurrences(of: "_", with: "/")
        encoded += String(repeating: "=", count: (4 - encoded.count % 4) % 4)
        guard let data = Data(base64Encoded: encoded),
              let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let exp = json["exp"] as? NSNumber else { return nil }
        return Date(timeIntervalSince1970: exp.doubleValue)
    }

    private static func notifyChange() {
        DispatchQueue.main.async { NotificationCenter.default.post(name: didChange, object: nil) }
    }

    static func message(_ error: Error) -> String {
        if let steam = error as? SteamError, let text = steam.errorDescription { return text }
        if let url = error as? URLError {
            switch url.code {
            case .notConnectedToInternet, .networkConnectionLost: return "无网络连接，请检查网络后重试。"
            case .timedOut: return "连接 Steam 超时，请稍后重试。"
            default: return "网络错误（\(url.code.rawValue)），请重试。"
            }
        }
        return error.localizedDescription
    }

    static func reason(_ error: Error) -> String {
        switch error {
        case SteamError.invalidCredentials: return "credentials"
        case SteamError.rateLimited: return "rate-limited"
        case SteamError.accountDisabled: return "disabled"
        case SteamError.authSessionExpired: return "expired"
        case SteamError.qrCodeExpired: return "qr-expired"
        case SteamError.rsaKeyFetchFailed: return "rsa"
        case SteamError.protobufError: return "protobuf"
        case SteamError.authenticationFailed: return "refused"
        case let url as URLError: return "url-\(url.code.rawValue)"
        default: return String(describing: type(of: error))
        }
    }
}

@MainActor
final class SteamSignInModel: ObservableObject {
    static let shared = SteamSignInModel()

    enum SignInMethod: String { case password, qr }

    @Published private(set) var accountName: String?
    @Published private(set) var qrImage: UIImage?
    @Published private(set) var qrLink: URL?
    @Published private(set) var guardPrompt: SteamGuardPrompt?
    @Published private(set) var signInBusy = false
    @Published var signInError: String?

    private let credentials = SteamCredentialAuth()
    private let qr = SteamQRAuth()
    private var signInTask: Task<Void, Never>?

    var signedIn: Bool { accountName != nil }

    init() { refresh() }

    func refresh() { accountName = SteamSignIn.accountName }

    func beginQR() {
        cancelSignIn()
        signInBusy = true; signInError = nil
        qr.onNewChallenge = { [weak self] image, url in
            self?.qrImage = image; self?.qrLink = URL(string: url)
        }
        signInTask = Task { @MainActor in
            do {
                let image = try await qr.beginQRAuth()
                qrImage = image
                if case .showingQR(_, let url) = qr.authState { qrLink = URL(string: url) }
                signInBusy = false
                let tokens = try await qr.pollForConfirmation()
                finishSignIn(account: tokens.accountName, refresh: tokens.refreshToken, access: tokens.accessToken, method: "qr")
            } catch is CancellationError {
            } catch {
                if !Task.isCancelled { failSignIn(error, method: "qr") }
            }
        }
    }

    func signIn(account: String, password: String) {
        cancelSignIn()
        let name = account.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !name.isEmpty, !password.isEmpty else { return }
        signInBusy = true; signInError = nil
        signInTask = Task { @MainActor in
            do {
                let prompt = try await credentials.begin(username: name, password: password)
                guardPrompt = prompt
                signInBusy = prompt == nil
                let tokens = try await credentials.pollForTokens()
                finishSignIn(account: tokens.accountName, refresh: tokens.refreshToken, access: tokens.accessToken, method: "password")
            } catch is CancellationError {
            } catch {
                if !Task.isCancelled { failSignIn(error, method: "password") }
            }
        }
    }

    func submitGuardCode(_ code: String) {
        guard let type = guardPrompt?.codeType, !code.trimmingCharacters(in: .whitespaces).isEmpty else { return }
        signInBusy = true; signInError = nil
        Task { @MainActor in
            do { try await credentials.submitSteamGuardCode(code, type: type) }
            catch { signInError = SteamSignIn.message(error); signInBusy = false }
        }
    }

    func cancelSignIn() {
        signInTask?.cancel(); signInTask = nil
        qr.cancel(); qr.onNewChallenge = nil
        qrImage = nil; qrLink = nil; guardPrompt = nil; signInBusy = false
    }

    func signOut() {
        cancelSignIn()
        SteamSignIn.signOut()
        refresh()
    }

    private func failSignIn(_ error: Error, method: String) {
        signInError = SteamSignIn.message(error)
        signInBusy = false; guardPrompt = nil; qrImage = nil; qrLink = nil
        SteamLog.event("[steam-signin] sign-in failed method=\(method) reason=\(SteamSignIn.reason(error))")
    }

    private func finishSignIn(account: String, refresh: String, access: String, method: String) {
        signInTask = nil; qr.onNewChallenge = nil
        qrImage = nil; qrLink = nil; guardPrompt = nil; signInBusy = false
        guard SteamSignIn.store(accountName: account, refreshToken: refresh, accessToken: access) else {
            signInError = "Steam 验证已通过，但无法在本机保存登录令牌。"
            return
        }
        signInError = nil
        self.refresh()
        SteamLog.event("[steam-signin] signed in method=\(method)")
    }
}

struct SteamSignInView: View {
    @ObservedObject private var steam = SteamSignInModel.shared
    @Environment(\.dismiss) private var dismiss
    @State private var method: SteamSignInModel.SignInMethod = UIDevice.current.userInterfaceIdiom == .pad ? .qr : .password
    @State private var account = ""
    @State private var password = ""
    @State private var code = ""
    @FocusState private var focus: Field?
    private enum Field { case account, password, code }

    var body: some View {
        NavigationStack {
            Form {
                Section {
                    VStack(alignment: .leading, spacing: 6) {
                        Label("登录 Steam 账号", systemImage: "person.crop.circle.fill").font(.title3.bold())
                        Text("仅用于验证《杀戮尖塔2》正版许可并从 Steam 创意工坊订阅与下载模组。")
                            .font(.footnote).foregroundStyle(.secondary)
                    }.padding(.vertical, 2)
                }
                if let name = steam.accountName {
                    Section {
                        LabeledContent("当前账号", value: name)
                        Button("退出登录", role: .destructive) { steam.signOut() }
                    }
                } else if let prompt = steam.guardPrompt {
                    guardSection(prompt)
                } else {
                    Section {
                        Picker("登录方式", selection: $method) {
                            Text("账号密码").tag(SteamSignInModel.SignInMethod.password)
                            Text("扫码 / App 登录").tag(SteamSignInModel.SignInMethod.qr)
                        }.pickerStyle(.segmented)
                    }
                    if method == .password { passwordSection } else { qrSection }
                }
                if let error = steam.signInError {
                    Section { Label(error, systemImage: "exclamationmark.triangle.fill").foregroundStyle(.red) }
                }
                Section {
                    Text("密码仅直接加密发送至 Steam 官方验证服务，不会保存在本地。登录令牌仅保存在本机隔离存储中，随时可退出清除。")
                        .font(.footnote).foregroundStyle(.secondary)
                }
            }
            .navigationTitle("Steam 登录")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button(steam.signedIn ? "完成" : "取消") { steam.cancelSignIn(); dismiss() }
                }
            }
            .onAppear {
                steam.refresh(); steam.signInError = nil
                guard !steam.signedIn else { return }
                if method == .qr { steam.beginQR() } else { focus = .account }
            }
            .onChange(of: method) { value in
                steam.signInError = nil
                guard !steam.signedIn else { return }
                if value == .qr { steam.beginQR() } else { steam.cancelSignIn(); focus = .account }
            }
            .onChange(of: steam.accountName) { name in
                if name != nil { dismiss() }
            }
            .onChange(of: steam.guardPrompt) { prompt in
                if prompt?.codeType != nil { focus = .code }
            }
            .onDisappear { if !steam.signedIn { steam.cancelSignIn() } }
        }
    }

    private var passwordSection: some View {
        Section {
            TextField("Steam 账号名（非邮箱）", text: $account)
                .textContentType(.username).textInputAutocapitalization(.never).autocorrectionDisabled()
                .focused($focus, equals: .account).submitLabel(.next).onSubmit { focus = .password }
            SecureField("密码", text: $password)
                .textContentType(.password).focused($focus, equals: .password)
                .submitLabel(.go).onSubmit(submit)
            Button(action: submit) {
                HStack {
                    Text("登录").fontWeight(.semibold)
                    if steam.signInBusy { Spacer(); ProgressView() }
                }
            }.disabled(account.trimmingCharacters(in: .whitespaces).isEmpty || password.isEmpty || steam.signInBusy)
        } footer: {
            Text("请填写 Steam 登录用户名（不是昵称或邮箱）。")
        }
    }

    private func submit() {
        guard !account.isEmpty, !password.isEmpty, !steam.signInBusy else { return }
        steam.signIn(account: account, password: password)
        password = ""
    }

    private func guardSection(_ prompt: SteamGuardPrompt) -> some View {
        Section("Steam 令牌验证") {
            if let type = prompt.codeType {
                Text(type == .device
                     ? "请输入手机 Steam App 中显示的令牌验证码。"
                     : "请输入 Steam 发送至邮箱的验证码" + (prompt.hint.isEmpty ? "。" : "（\(prompt.hint)）。"))
                TextField("验证码", text: $code)
                    .textContentType(.oneTimeCode).textInputAutocapitalization(.characters).autocorrectionDisabled()
                    .font(.title3.monospaced()).focused($focus, equals: .code)
                    .submitLabel(.go).onSubmit { steam.submitGuardCode(code) }
                Button {
                    steam.submitGuardCode(code)
                } label: {
                    HStack { Text("继续").fontWeight(.semibold); if steam.signInBusy { Spacer(); ProgressView() } }
                }.disabled(code.trimmingCharacters(in: .whitespaces).count < 5 || steam.signInBusy)
            }
            if prompt.canApprove {
                HStack(spacing: 12) {
                    ProgressView()
                    Text("或直接在手机 Steam App 中点击「批准登录」").foregroundStyle(.secondary)
                }
            }
            Button("重新开始", role: .cancel) { code = ""; steam.cancelSignIn() }
        }
    }

    private var qrSection: some View {
        Section {
            if let image = steam.qrImage {
                Image(uiImage: image).interpolation(.none).resizable().scaledToFit()
                    .frame(maxWidth: 220).padding(12)
                    .background(Color.white, in: RoundedRectangle(cornerRadius: 14))
                    .frame(maxWidth: .infinity)
                Text("使用另一台设备的 Steam App 扫码，或点击下方直接拉起本机 Steam App 确认。")
                    .font(.footnote)
                if let link = steam.qrLink {
                    Button { UIApplication.shared.open(link) } label: {
                        Label("在本机 Steam App 中打开", systemImage: "arrow.up.forward.app")
                    }
                }
                HStack(spacing: 12) { ProgressView(); Text("等待 Steam App 确认…").foregroundStyle(.secondary) }
            } else if steam.signInBusy {
                HStack(spacing: 12) { ProgressView(); Text("正在获取登录二维码…").foregroundStyle(.secondary) }
            } else {
                Button("刷新二维码") { steam.beginQR() }
            }
        }
    }
}
