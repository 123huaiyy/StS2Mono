import SwiftUI
import UIKit
import WebKit

// MARK: - C Exports for StS2Mono.dylib / C# P/Invoke

@_cdecl("sts2mono_sync_workshop_mods")
public func sts2mono_sync_workshop_mods() -> Int32 {
    StS2Workshop.syncAtStartup()
    return 0
}

@_cdecl("sts2mono_open_workshop_ui")
public func sts2mono_open_workshop_ui(_ initialTab: Int32) -> Int32 {
    DispatchQueue.main.async {
        StS2WorkshopPresenter.present(initialTab: Int(initialTab))
    }
    return 0
}

@MainActor
private enum StS2WorkshopPresenter {
    private static weak var activeController: UIViewController?

    static func present(initialTab: Int) {
        if activeController?.presentingViewController != nil {
            return
        }
        guard let presenter = topViewController() else {
            SteamLog.event("[sts2-workshop] could not find active UIViewController to present Mod Hub")
            return
        }

        let rootView = StS2ModHubRootView(initialTab: initialTab) {
            activeController?.dismiss(animated: true)
            activeController = nil
        }
        let host = StS2LandscapeHostingController(rootView: rootView)
        host.modalPresentationStyle = .fullScreen
        activeController = host
        presenter.present(host, animated: true)
    }

    private static func topViewController() -> UIViewController? {
        let scenes = UIApplication.shared.connectedScenes.compactMap { $0 as? UIWindowScene }
        let keyWindow = scenes
            .flatMap(\.windows)
            .first(where: \.isKeyWindow) ?? scenes.flatMap(\.windows).first
        var top = keyWindow?.rootViewController
        while let presented = top?.presentedViewController {
            top = presented
        }
        return top
    }
}

private final class StS2LandscapeHostingController<Content: View>: UIHostingController<Content> {
    override var supportedInterfaceOrientations: UIInterfaceOrientationMask { .landscape }
    override var prefersStatusBarHidden: Bool { true }
}

// MARK: - Root Hub (Tab 0: Mod Manager, Tab 1: Steam Workshop, Tab 2: Steam Cloud Saves)

private enum HubTab: Int {
    case mods = 0
    case workshop = 1
    case cloudSaves = 2
}

private enum WorkshopRoute: Hashable {
    case browse
    case details(SteamWorkshopItem)
}

struct StS2ModHubRootView: View {
    let close: () -> Void
    @State private var tab: HubTab
    @State private var path: [WorkshopRoute] = []
    @ObservedObject private var modManager = StS2ModManagerModel.shared
    @ObservedObject private var steam = StS2SteamAccount.shared
    @ObservedObject private var workshop = StS2WorkshopModel.shared
    @ObservedObject private var cloudSync = StS2CloudSyncModel.shared

    init(initialTab: Int, close: @escaping () -> Void) {
        self.close = close
        switch initialTab {
        case 1: _tab = State(initialValue: .workshop)
        case 2: _tab = State(initialValue: .cloudSaves)
        default: _tab = State(initialValue: .mods)
        }
    }

    var body: some View {
        NavigationStack(path: $path) {
            VStack(spacing: 0) {
                headerBar
                if cloudSync.hasPendingRestart || modManager.hasPendingRestart {
                    HStack(spacing: 8) {
                        Image(systemName: "arrow.clockwise.circle.fill")
                        Text(cloudSync.hasPendingRestart
                             ? "云存档已写入本地，请立即完全退出并重启游戏生效（请勿继续当前对局以免覆盖）。"
                             : "模组变更已保存，完全退出并重新启动游戏后生效。")
                            .font(.footnote.weight(.medium))
                        Spacer()
                    }
                    .padding(.horizontal, 14)
                    .padding(.vertical, 8)
                    .background(Color.orange.opacity(0.22))
                    .foregroundStyle(.orange)
                }
                if let banner = modManager.statusBanner {
                    HStack {
                        Text(banner).font(.footnote)
                        Spacer()
                        Button("知道了") { modManager.statusBanner = nil }.font(.footnote.bold())
                    }
                    .padding(.horizontal, 14)
                    .padding(.vertical, 6)
                    .background(Color.blue.opacity(0.18))
                }
                Group {
                    switch tab {
                    case .mods:
                        StS2ModManagerTabView(
                            openWorkshop: { tab = .workshop },
                            openWorkshopItem: { wid, title in
                                let target = workshop.cachedItem(id: wid)
                                    ?? SteamWorkshopItem(id: wid, appID: StS2Workshop.appID, title: title)
                                path.append(.details(target))
                            }
                        )
                    case .workshop:
                        StS2WorkshopTabView(openDetails: { item in
                            path.append(.details(item))
                        })
                    case .cloudSaves:
                        StS2CloudSyncTabView()
                    }
                }
            }
            .toolbar(.hidden, for: .navigationBar)
            .navigationDestination(for: WorkshopRoute.self) { route in
                switch route {
                case .browse:
                    subPage("浏览 Steam 创意工坊") {
                        StS2WorkshopBrowseView()
                    }
                case .details(let item):
                    subPage("模组详情") {
                        StS2WorkshopDetailsView(item: item, openDetails: { next in
                            path.append(.details(next))
                        })
                    }
                }
            }
        }
        .preferredColorScheme(.dark)
        .statusBarHidden(true)
        .onAppear {
            modManager.reload()
            cloudSync.reloadLocalOnly()
        }
    }

    private var headerBar: some View {
        HStack(spacing: 12) {
            Button(action: close) {
                Label("返回游戏", systemImage: "chevron.left")
                    .font(.subheadline.weight(.semibold))
                    .padding(.horizontal, 10)
                    .frame(minHeight: 40)
                    .contentShape(Rectangle())
            }
            .buttonStyle(.plain)

            Picker("视图", selection: $tab) {
                Text("模组 (\(modManager.mods.count))").tag(HubTab.mods)
                Text("创意工坊").tag(HubTab.workshop)
                Text("Steam 云存档").tag(HubTab.cloudSaves)
            }
            .pickerStyle(.segmented)
            .frame(maxWidth: 440)

            Spacer()

            Button {
                modManager.reload()
                if tab == .workshop && steam.workshopReady {
                    Task { await workshop.refresh() }
                } else if tab == .cloudSaves {
                    if steam.workshopReady {
                        Task { await cloudSync.refresh() }
                    } else {
                        cloudSync.reloadLocalOnly()
                    }
                } else if tab == .mods {
                    workshop.resetPreviewFetchAttempts()
                    let ids = modManager.mods.compactMap(\.workshopID)
                    if !ids.isEmpty {
                        Task { await workshop.ensurePreviewURLs(for: ids) }
                    }
                }
            } label: {
                Image(systemName: "arrow.clockwise")
                    .frame(minWidth: 36, minHeight: 36)
            }
            .buttonStyle(.plain)
            .disabled(tab == .cloudSaves && cloudSync.isBusy)
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 6)
        .background(.bar)
    }

    private func subPage<Content: View>(_ title: String, @ViewBuilder content: () -> Content) -> some View {
        VStack(spacing: 0) {
            HStack(spacing: 12) {
                Button {
                    if !path.isEmpty { path.removeLast() }
                } label: {
                    Label("返回", systemImage: "chevron.left")
                        .padding(.horizontal, 10)
                        .frame(minHeight: 40)
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                Text(title).font(.headline)
                Spacer()
            }
            .padding(.horizontal, 8)
            .background(.bar)
            content()
        }
        .toolbar(.hidden, for: .navigationBar)
    }
}

// MARK: - Tab 1: Mod Manager & Auto-Compat Diagnostics

private enum ModListGroupingMode: String, CaseIterable, Identifiable {
    case categorized = "categorized"
    case unified = "unified"
    var id: String { rawValue }
}

private struct StS2ModManagerTabView: View {
    let openWorkshop: () -> Void
    let openWorkshopItem: (UInt64, String) -> Void
    @ObservedObject private var manager = StS2ModManagerModel.shared
    @ObservedObject private var steam = StS2SteamAccount.shared
    @ObservedObject private var workshop = StS2WorkshopModel.shared
    @AppStorage("sts2ModListGroupingMode") private var groupingModeRaw = ModListGroupingMode.categorized.rawValue
    @State private var search = ""
    @State private var expandedModId: String?

    private var groupingMode: ModListGroupingMode {
        ModListGroupingMode(rawValue: groupingModeRaw) ?? .categorized
    }

    private var workshopIDsKey: String {
        manager.mods.compactMap(\.workshopID).sorted().map(String.init).joined(separator: ",")
    }

    private var filteredMods: [DiscoveredMod] {
        let q = search.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard !q.isEmpty else { return manager.mods }
        let extractedID = StS2WorkshopModel.extractWorkshopIDQuery(search)
        return manager.mods.filter { mod in
            mod.name.lowercased().contains(q)
                || mod.id.lowercased().contains(q)
                || mod.author.lowercased().contains(q)
                || (mod.workshopID.map { String($0).contains(q) } ?? false)
                || (extractedID != nil && mod.workshopID == extractedID)
        }
    }

    private var workshopMods: [DiscoveredMod] {
        filteredMods.filter { $0.isRecognizedWorkshop }
    }

    private var nonWorkshopMods: [DiscoveredMod] {
        filteredMods.filter { !$0.isRecognizedWorkshop }
    }

    var body: some View {
        List {
            Section("自动兼容与创意工坊设置") {
                Toggle("自动适配老版本模组与 iOS 兼容修复", isOn: Binding(
                    get: { manager.control.autoCompatEnabled },
                    set: { manager.setAutoCompat($0) }
                ))
                Toggle("启用 Steam 创意工坊模组挂载", isOn: Binding(
                    get: { manager.control.workshopEnabled },
                    set: { manager.setWorkshopEnabled($0) }
                ))
                HStack {
                    Button {
                        manager.clearCompatCache()
                    } label: {
                        Label("清空兼容缓存（重新体检）", systemImage: "wand.and.stars")
                    }
                    Spacer()
                    Button(action: openWorkshop) {
                        Label("去创意工坊下载", systemImage: "square.stack.3d.up")
                    }
                    .buttonStyle(.borderedProminent)
                }
            }

            if !manager.control.quarantined.isEmpty {
                Section("崩溃哨兵自动隔离（防止启动闪退）") {
                    ForEach(Array(manager.control.quarantined.keys.sorted()), id: \.self) { modId in
                        if let info = manager.control.quarantined[modId] {
                            VStack(alignment: .leading, spacing: 6) {
                                HStack {
                                    Label(modId, systemImage: "exclamationmark.octagon.fill")
                                        .font(.headline)
                                        .foregroundStyle(.red)
                                    Spacer()
                                    Button("解除隔离") { manager.clearQuarantine(modId) }
                                        .buttonStyle(.bordered)
                                }
                                Text(info.reason)
                                    .font(.caption)
                                    .foregroundStyle(.secondary)
                            }
                            .padding(.vertical, 2)
                        }
                    }
                }
            }

            Section {
                TextField("搜索模组名称、ID 或工坊 ID", text: $search)
                    .textInputAutocapitalization(.never)
                    .autocorrectionDisabled()
                HStack(spacing: 10) {
                    Text("列表分类")
                        .font(.subheadline)
                        .foregroundStyle(.secondary)
                    Spacer()
                    Picker("列表分类", selection: $groupingModeRaw) {
                        Text("分类显示").tag(ModListGroupingMode.categorized.rawValue)
                        Text("全部一类").tag(ModListGroupingMode.unified.rawValue)
                    }
                    .pickerStyle(.segmented)
                    .frame(maxWidth: 220)
                }
            } header: {
                Text("已安装模组（\(filteredMods.count)） · 游戏版本 \(manager.report.gameVersion)")
            }

            if groupingMode == .categorized {
                Section("工坊 Mod（\(workshopMods.count)）") {
                    if workshopMods.isEmpty {
                        Text(search.isEmpty
                             ? "暂未检测到 Steam 创意工坊 Mod。可在「Steam 创意工坊」标签页订阅下载。"
                             : "没有匹配的工坊 Mod。")
                            .font(.callout)
                            .foregroundStyle(.secondary)
                    } else {
                        ForEach(workshopMods) { mod in
                            modRow(mod)
                        }
                    }
                }

                Section("非工坊 Mod（\(nonWorkshopMods.count)）") {
                    if nonWorkshopMods.isEmpty {
                        Text(search.isEmpty
                             ? "暂未检测到非工坊 / 手动导入的 Mod。"
                             : "没有匹配的非工坊 Mod。")
                            .font(.callout)
                            .foregroundStyle(.secondary)
                    } else {
                        ForEach(nonWorkshopMods) { mod in
                            modRow(mod)
                        }
                    }
                }
            } else {
                Section("全部模组（\(filteredMods.count)）") {
                    if filteredMods.isEmpty {
                        Text(manager.mods.isEmpty
                             ? "暂未检测到模组。你可以从 Steam 创意工坊下载，或把解压后的模组放进 Documents/mods。"
                             : "没有匹配的模组。")
                            .foregroundStyle(.secondary)
                    } else {
                        ForEach(filteredMods) { mod in
                            modRow(mod)
                        }
                    }
                }
            }
        }
        .task(id: "\(workshopIDsKey)-\(steam.workshopReady)") {
            let ids = manager.mods.compactMap(\.workshopID)
            if !ids.isEmpty {
                await workshop.ensurePreviewURLs(for: ids)
            }
        }
    }

    private func modRow(_ mod: DiscoveredMod) -> some View {
        let diag = manager.compatInfo(for: mod.id)
        let quarantined = manager.control.quarantined[mod.id] != nil
        let isExpanded = expandedModId == mod.id
        let remotePreview = mod.workshopID.flatMap { workshop.previewURL(for: $0) }

        return VStack(alignment: .leading, spacing: 6) {
            HStack(alignment: .center, spacing: 10) {
                StS2ModThumbnail(mod: mod, remoteURL: remotePreview)
                VStack(alignment: .leading, spacing: 3) {
                    HStack(spacing: 6) {
                        Text(mod.name).font(.body.weight(.semibold))
                        sourceBadge(
                            mod.isRecognizedWorkshop ? "工坊 Mod" : "非工坊 Mod",
                            color: mod.isRecognizedWorkshop ? .blue : .gray
                        )
                        if let diag {
                            statusBadge(diag.status)
                        }
                    }
                    HStack(spacing: 8) {
                        Text(mod.id).font(.caption2.monospaced()).foregroundStyle(.secondary)
                        if let wid = mod.workshopID {
                            Text("工坊 ID: \(wid)")
                                .font(.caption2.monospaced().weight(.medium))
                                .foregroundStyle(.cyan)
                        } else {
                            Text("工坊 ID: 未知")
                                .font(.caption2)
                                .foregroundStyle(.secondary)
                        }
                    }
                    HStack(spacing: 8) {
                        if !mod.version.isEmpty {
                            Text("v\(mod.version)").font(.caption2).foregroundStyle(.secondary)
                        }
                        if !mod.minGameVersion.isEmpty {
                            Text("要求游戏 \(mod.minGameVersion)").font(.caption2).foregroundStyle(.secondary)
                        }
                        if mod.hasDll { Text("DLL").font(.caption2.bold()).foregroundStyle(.teal) }
                        if mod.hasPck { Text("PCK").font(.caption2.bold()).foregroundStyle(.purple) }
                    }
                    if let diag, !diag.summary.isEmpty {
                        Text(diag.summary)
                            .font(.caption)
                            .foregroundStyle(diag.status == "failed" || diag.status == "quarantined" ? .red : .secondary)
                    }
                }
                Spacer()
                Toggle("", isOn: Binding(
                    get: { manager.isEnabled(mod.id) },
                    set: { manager.setEnabled(mod.id, enabled: $0) }
                ))
                .labelsHidden()
                .disabled(quarantined)
            }
            .contentShape(Rectangle())
            .onTapGesture {
                expandedModId = isExpanded ? nil : mod.id
            }

            if isExpanded {
                VStack(alignment: .leading, spacing: 6) {
                    if let wid = mod.workshopID {
                        HStack(spacing: 10) {
                            Button {
                                UIPasteboard.general.string = String(wid)
                                manager.statusBanner = "已复制工坊 ID：\(wid)"
                            } label: {
                                Label("复制工坊 ID (\(wid))", systemImage: "doc.on.doc")
                                    .font(.caption)
                            }
                            .buttonStyle(.bordered)

                            Button {
                                openWorkshopItem(wid, mod.name)
                            } label: {
                                Label("在工坊中查看", systemImage: "arrow.up.right.square")
                                    .font(.caption)
                            }
                            .buttonStyle(.bordered)
                            .disabled(!steam.workshopReady)
                        }
                    }
                    if !mod.author.isEmpty {
                        Text("作者：\(mod.author)").font(.caption).foregroundStyle(.secondary)
                    }
                    if !mod.description.isEmpty {
                        Text(mod.description).font(.caption).foregroundStyle(.secondary).lineLimit(4)
                    }
                    if let diag {
                        ForEach(diag.actions, id: \.self) { action in
                            Label(action, systemImage: "checkmark.seal.fill")
                                .font(.caption)
                                .foregroundStyle(.teal)
                        }
                        ForEach(diag.warnings, id: \.self) { warn in
                            Label(warn, systemImage: "exclamationmark.triangle.fill")
                                .font(.caption)
                                .foregroundStyle(.orange)
                        }
                        ForEach(diag.errors, id: \.self) { err in
                            Label(err, systemImage: "xmark.octagon.fill")
                                .font(.caption)
                                .foregroundStyle(.red)
                        }
                    }
                }
                .padding(.top, 4)
            }
        }
        .padding(.vertical, 3)
    }

    private func sourceBadge(_ text: String, color: Color) -> some View {
        Text(text)
            .font(.caption2.weight(.semibold))
            .padding(.horizontal, 6)
            .padding(.vertical, 2)
            .background(color.opacity(0.22), in: Capsule())
            .foregroundStyle(color)
    }

    private func statusBadge(_ status: String) -> some View {
        let (label, color): (String, Color) = {
            switch status {
            case "loaded": return ("正常", .green)
            case "adapted": return ("已自动适配", .teal)
            case "warning": return ("兼容提醒", .orange)
            case "quarantined": return ("已崩溃隔离", .red)
            case "failed": return ("加载失败", .red)
            case "disabled": return ("已关闭", .gray)
            default: return ("待启动检测", .secondary)
            }
        }()
        return sourceBadge(label, color: color)
    }
}

private struct StS2ModThumbnail: View {
    let mod: DiscoveredMod
    let remoteURL: URL?

    var body: some View {
        Group {
            if let remoteURL {
                AsyncImage(url: remoteURL) { phase in
                    switch phase {
                    case .success(let image):
                        image.resizable().scaledToFill()
                    case .failure:
                        localOrPlaceholder
                    case .empty:
                        localOrPlaceholder
                    @unknown default:
                        localOrPlaceholder
                    }
                }
            } else {
                localOrPlaceholder
            }
        }
        .frame(width: 54, height: 54)
        .background(Color(uiColor: .tertiarySystemFill))
        .clipShape(RoundedRectangle(cornerRadius: 8))
        .overlay(
            RoundedRectangle(cornerRadius: 8)
                .stroke(Color.white.opacity(0.08), lineWidth: 0.75)
        )
    }

    @ViewBuilder
    private var localOrPlaceholder: some View {
        if let path = mod.localIconPath, let uiImage = UIImage(contentsOfFile: path) {
            Image(uiImage: uiImage)
                .resizable()
                .scaledToFill()
        } else {
            ZStack {
                LinearGradient(
                    colors: mod.isRecognizedWorkshop
                        ? [Color.blue.opacity(0.28), Color.cyan.opacity(0.14)]
                        : [Color.purple.opacity(0.25), Color.teal.opacity(0.14)],
                    startPoint: .topLeading,
                    endPoint: .bottomTrailing
                )
                Image(systemName: mod.isRecognizedWorkshop ? "square.stack.3d.up.fill" : "puzzlepiece.extension.fill")
                    .font(.title3)
                    .foregroundStyle(mod.isRecognizedWorkshop ? Color.cyan : Color.purple)
            }
        }
    }
}

// MARK: - Tab 2: Steam Workshop (Gated by AppID 2868840 Ownership)

private struct StS2WorkshopTabView: View {
    let openDetails: (SteamWorkshopItem) -> Void
    @ObservedObject private var steam = StS2SteamAccount.shared
    @ObservedObject private var workshop = StS2WorkshopModel.shared
    @State private var showSignIn = false
    @State private var quickIDInput = ""
    @State private var lookingUpID = false
    @State private var quickIDError: String?

    var body: some View {
        Form {
            Section {
                if steam.signedIn {
                    if let name = SteamSignIn.accountName {
                        LabeledContent("Steam 账号", value: name)
                    }
                    if steam.checkingLicense {
                        HStack(spacing: 10) {
                            ProgressView()
                            Text("正在向 Steam 验证《杀戮尖塔2》正版许可…")
                        }
                    } else if steam.workshopReady {
                        Label("已验证《杀戮尖塔2》正版许可", systemImage: "checkmark.seal.fill")
                            .foregroundStyle(.green)
                    } else {
                        Button("验证《杀戮尖塔2》正版许可") {
                            Task { await steam.authorizeSlayTheSpire2() }
                        }
                    }
                    Button("退出 Steam 登录", role: .destructive) {
                        SteamSignInModel.shared.signOut()
                    }
                } else {
                    Button {
                        showSignIn = true
                    } label: {
                        Label("登录 Steam 账号", systemImage: "person.badge.key.fill")
                    }
                }
                if let err = steam.licenseError {
                    Label(err, systemImage: "exclamationmark.triangle.fill")
                        .font(.footnote)
                        .foregroundStyle(.orange)
                }
            } header: {
                Text("正版账号验证")
            } footer: {
                Text("仅拥有《杀戮尖塔2》（AppID 2868840）正版许可的 Steam 账号可浏览、订阅并下载创意工坊模组。")
            }

            if steam.workshopReady {
                Section("创意工坊") {
                    NavigationLink(value: WorkshopRoute.browse) {
                        Label("浏览与搜索创意工坊（支持按模组 ID 搜索）", systemImage: "magnifyingglass")
                    }
                    VStack(alignment: .leading, spacing: 6) {
                        HStack(spacing: 8) {
                            TextField("输入工坊 ID 或粘贴工坊链接直达", text: $quickIDInput)
                                .textInputAutocapitalization(.never)
                                .autocorrectionDisabled()
                                .submitLabel(.search)
                                .onSubmit { Task { await submitQuickIDLookup() } }
                            if lookingUpID {
                                ProgressView()
                            } else {
                                Button("按 ID 查找") {
                                    Task { await submitQuickIDLookup() }
                                }
                                .buttonStyle(.borderedProminent)
                                .disabled(quickIDInput.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                            }
                        }
                        if let quickIDError {
                            Text(quickIDError)
                                .font(.caption)
                                .foregroundStyle(.orange)
                        }
                    }
                    let pending = workshop.pending
                    if !pending.isEmpty {
                        Button {
                            workshop.downloadAll()
                        } label: {
                            Label("一键下载/更新全部订阅（\(pending.count) 项）", systemImage: "arrow.down.circle.fill")
                        }
                    }
                    if let url = URL(string: "https://steamcommunity.com/app/2868840/workshop/") {
                        Link(destination: url) {
                            Label("在 Safari 中打开创意工坊", systemImage: "safari")
                        }
                    }
                }

                Section {
                    if workshop.loading && workshop.subscribed == nil {
                        HStack(spacing: 10) {
                            ProgressView()
                            Text("正在读取订阅列表…")
                        }
                    } else if let subscribed = workshop.subscribed {
                        if subscribed.isEmpty {
                            Text("暂无已订阅模组，点击上方「浏览与搜索创意工坊」添加。")
                                .foregroundStyle(.secondary)
                        } else {
                            ForEach(subscribed) { item in
                                workshopRow(item, subscribed: true)
                            }
                        }
                    }
                } header: {
                    Text(workshop.subscribed.map { "已订阅模组（\($0.count)）" } ?? "已订阅模组")
                }

                if !workshop.unsubscribedInstalled.isEmpty {
                    Section("本地已保留但未订阅") {
                        ForEach(workshop.unsubscribedInstalled) { item in
                            workshopRow(item, subscribed: false)
                        }
                    }
                }
            }
        }
        .task(id: "\(steam.signedIn)-\(SteamSignIn.accountName ?? "")") {
            if steam.signedIn {
                await steam.authorizeSlayTheSpire2()
                if steam.workshopReady {
                    await workshop.refresh()
                }
            }
        }
        .sheet(isPresented: $showSignIn) {
            SteamSignInView()
        }
        .alert("Steam 创意工坊", isPresented: Binding(
            get: { workshop.error != nil },
            set: { if !$0 { workshop.error = nil } }
        )) {
            Button("好", role: .cancel) { workshop.error = nil }
        } message: {
            Text(workshop.error ?? "")
        }
    }

    private func workshopRow(_ item: SteamWorkshopItem, subscribed: Bool) -> some View {
        let onDisk = workshop.isOnDisk(item)
        let job = workshop.jobs[item.id]
        return NavigationLink(value: WorkshopRoute.details(item)) {
            StS2WorkshopItemRow(item: item)
        }
        .swipeActions(edge: .trailing) {
            if subscribed {
                Button("取消订阅并删除", role: .destructive) {
                    Task { await workshop.unsubscribe(item, remove: true) }
                }
            } else if onDisk {
                Button("删除文件", role: .destructive) {
                    Task { await workshop.remove(item) }
                }
            }
        }
        .swipeActions(edge: .leading) {
            if job == nil, item.downloadable, !onDisk || workshop.record.needsUpdate(item) {
                Button(onDisk ? "更新" : "下载") { workshop.download(item) }
                    .tint(.accentColor)
            }
        }
        .contextMenu {
            if job == nil, item.downloadable {
                Button { workshop.download(item) } label: {
                    Label(onDisk ? (workshop.record.needsUpdate(item) ? "更新" : "重新下载") : "下载", systemImage: "arrow.down.circle")
                }
            }
            if job != nil {
                Button { workshop.cancel(item.id) } label: { Label("停止下载", systemImage: "stop.circle") }
            }
            if subscribed {
                Button(role: .destructive) {
                    Task { await workshop.unsubscribe(item, remove: true) }
                } label: { Label("取消订阅并删除", systemImage: "minus.circle") }
            } else {
                Button {
                    Task { await workshop.subscribe(item) }
                } label: { Label("重新订阅", systemImage: "plus.circle") }
                if onDisk {
                    Button(role: .destructive) {
                        Task { await workshop.remove(item) }
                    } label: { Label("删除本地文件", systemImage: "trash") }
                }
            }
        }
    }

    private func submitQuickIDLookup() async {
        guard !lookingUpID else { return }
        guard let wid = StS2WorkshopModel.extractWorkshopIDQuery(quickIDInput) else {
            quickIDError = "请输入 6~14 位纯数字工坊 ID（如 3737335127），或粘贴含 ?id= 的 Steam 工坊链接。"
            return
        }
        lookingUpID = true
        quickIDError = nil
        defer { lookingUpID = false }
        do {
            switch try await workshop.lookupByID(wid) {
            case .found(let item):
                quickIDInput = ""
                openDetails(item)
            case .wrongApp(let appID, let title):
                quickIDError = "工坊 ID \(wid)（「\(title)」）属于其他游戏（AppID \(appID)），不是《杀戮尖塔2》模组。"
            case .notFound:
                quickIDError = "未找到工坊 ID 为 \(wid) 的模组（可能已被删除、设为私密或 ID 输入有误）。"
            }
        } catch is CancellationError {
        } catch {
            quickIDError = (error as? LocalizedError)?.errorDescription ?? SteamSignIn.message(error)
        }
    }
}

// MARK: - Workshop Browse & Details Views (Adaptive for iPhone & iPad)

private func formatBytes(_ bytes: UInt64) -> String {
    ByteCountFormatter.string(fromByteCount: Int64(clamping: bytes), countStyle: .file)
}

private func formatCompactCount(_ value: Int) -> String {
    if value < 10_000 {
        return "\(value)"
    }
    let wan = Double(value) / 10_000.0
    if wan >= 100 {
        return "\(Int(wan.rounded()))万"
    }
    let formatted = String(format: "%.1f", wan)
    return (formatted.hasSuffix(".0") ? String(formatted.dropLast(2)) : formatted) + "万"
}

private enum WorkshopDateFormatters {
    static let day: DateFormatter = {
        let df = DateFormatter()
        df.locale = Locale(identifier: "zh_CN")
        df.dateFormat = "yyyy-MM-dd"
        return df
    }()

    static let comment: DateFormatter = {
        let df = DateFormatter()
        df.locale = Locale(identifier: "zh_CN")
        df.dateFormat = "yyyy-MM-dd HH:mm"
        return df
    }()
}

private func formatDateShort(_ unixSeconds: UInt32) -> String? {
    guard unixSeconds > 0 else { return nil }
    return WorkshopDateFormatters.day.string(from: Date(timeIntervalSince1970: TimeInterval(unixSeconds)))
}

private func formatCommentTime(timestamp: UInt32?, fallback: String) -> String {
    if let ts = timestamp, ts > 0 {
        return WorkshopDateFormatters.comment.string(from: Date(timeIntervalSince1970: TimeInterval(ts)))
    }
    return fallback
}

private struct StS2WorkshopItemRow: View {
    let item: SteamWorkshopItem
    @ObservedObject private var workshop = StS2WorkshopModel.shared

    var body: some View {
        HStack(alignment: .top, spacing: 12) {
            AsyncImage(url: item.normalizedPreviewURL) { image in
                image.resizable().scaledToFill()
            } placeholder: {
                Image(systemName: "square.stack.3d.up").foregroundStyle(.secondary)
            }
            .frame(width: 56, height: 56)
            .background(Color(uiColor: .tertiarySystemFill))
            .clipShape(RoundedRectangle(cornerRadius: 8))

            VStack(alignment: .leading, spacing: 4) {
                Text(item.title).font(.body).lineLimit(2)
                HStack(spacing: 8) {
                    Text("工坊 ID: \(item.id)")
                        .font(.caption2.monospaced())
                        .foregroundStyle(.secondary)
                    if let comments = item.publicCommentCount {
                        Label("\(formatCompactCount(comments)) 评论", systemImage: "bubble.left")
                            .font(.caption2)
                            .foregroundStyle(.secondary)
                    }
                    if item.hasHighNegativeRatio {
                        Label("差评较多", systemImage: "exclamationmark.triangle.fill")
                            .font(.caption2.weight(.semibold))
                            .foregroundStyle(.orange)
                    }
                }
                StS2WorkshopItemStatus(item: item)
                if !item.summary.isEmpty {
                    Text(item.summary).font(.caption).foregroundStyle(.secondary).lineLimit(2)
                }
            }
        }
        .padding(.vertical, 2)
    }
}

private struct StS2WorkshopSubscribedBadge: View {
    let text: String
    var color: Color = .green

    var body: some View {
        Label(text, systemImage: "checkmark.circle.fill")
            .font(.caption.weight(.semibold))
            .padding(.horizontal, 8)
            .padding(.vertical, 3)
            .background(color.opacity(0.20), in: Capsule())
            .foregroundStyle(color)
    }
}

private struct StS2WorkshopItemStatus: View {
    let item: SteamWorkshopItem
    @ObservedObject private var workshop = StS2WorkshopModel.shared

    var body: some View {
        switch workshop.jobs[item.id] {
        case .queued:
            Text("排队等待下载…").font(.caption).foregroundStyle(.secondary)
        case .active(let progress):
            VStack(alignment: .leading, spacing: 2) {
                ProgressView(value: progress.fraction)
                Text(progress.totalBytes > 0
                     ? "\(Int(progress.fraction * 100))% · \(formatBytes(progress.totalBytes))"
                     : "准备下载中…")
                    .font(.caption).foregroundStyle(.secondary).monospacedDigit()
            }
        case .failed(let message):
            Text(message).font(.caption).foregroundStyle(.orange)
        case nil:
            statusLine
        }
    }

    @ViewBuilder
    private var statusLine: some View {
        if item.isCollection {
            Text("合集：请点开查看合集内的单个模组").font(.caption).foregroundStyle(.secondary)
        } else if item.banned {
            Text("已被 Steam 下架").font(.caption).foregroundStyle(.orange)
        } else if !item.isContent {
            Text("非模组内容").font(.caption).foregroundStyle(.secondary)
        } else if workshop.isSubscribed(item) && workshop.isOnDisk(item) {
            let size = workshop.record.entries[item.id]?.size ?? 0
            let needsUpd = workshop.record.needsUpdate(item)
            let suffix = size > 0 ? " · \(formatBytes(size))" : ""
            Label(
                needsUpd ? "已订阅 · 已安装\(suffix) · 有更新" : "已订阅 · 已安装\(suffix)",
                systemImage: "checkmark.circle.fill"
            )
            .font(.caption.weight(.medium))
            .foregroundStyle(needsUpd ? .orange : .green)
        } else if workshop.isSubscribed(item) {
            let suffix = item.fileSize > 0 ? " · \(formatBytes(item.fileSize))" : ""
            Label("已订阅 · 待下载\(suffix)", systemImage: "checkmark.circle.fill")
                .font(.caption.weight(.medium))
                .foregroundStyle(.green)
        } else if workshop.isOnDisk(item) {
            let size = workshop.record.entries[item.id]?.size ?? 0
            let suffix = size > 0 ? " · \(formatBytes(size))" : ""
            Text("本地已保留（未订阅）\(suffix)").font(.caption).foregroundStyle(.secondary)
        } else {
            Text(item.fileSize > 0 ? "未订阅 · \(formatBytes(item.fileSize))" : "未订阅")
                .font(.caption)
                .foregroundStyle(.secondary)
        }
    }
}

private enum WorkshopBrowseSearchMode: String, CaseIterable, Identifiable {
    case smart = "smart"
    case exactID = "id"
    var id: String { rawValue }
}

private struct StS2WorkshopBrowseView: View {
    @ObservedObject private var workshop = StS2WorkshopModel.shared
    @AppStorage("sts2WorkshopColumns") private var columns = UIDevice.current.userInterfaceIdiom == .pad ? 3 : 2
    @State private var order: SteamWorkshopRequests.Order = .trend
    @State private var searchMode: WorkshopBrowseSearchMode = .smart
    @State private var search = ""
    @State private var submittedSearch = ""
    @State private var forceKeywordSearch = false
    @State private var idLookupBanner: String?
    @State private var canFallbackToKeyword = false
    @State private var items: [SteamWorkshopItem] = []
    @State private var total = 0
    @State private var page: UInt32 = 0
    @State private var loading = false
    @State private var failure: String?
    @State private var requestID = UUID()
    @FocusState private var searchFocused: Bool

    private var grid: [GridItem] {
        Array(repeating: GridItem(.flexible(minimum: 0), spacing: 10, alignment: .top), count: columns == 3 ? 3 : 2)
    }

    private var searchPlaceholder: String {
        searchMode == .exactID
            ? "输入工坊数字 ID（如 3737335127）或粘贴工坊链接"
            : "搜索模组名称、工坊 ID 或工坊链接"
    }

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 12) {
                VStack(alignment: .leading, spacing: 8) {
                    HStack {
                        TextField(searchPlaceholder, text: $search)
                            .textFieldStyle(.roundedBorder)
                            .textInputAutocapitalization(.never)
                            .autocorrectionDisabled()
                            .focused($searchFocused)
                            .submitLabel(.search)
                            .onSubmit(submitSearch)
                        Button(searchMode == .exactID ? "按 ID 查找" : "搜索", action: submitSearch)
                            .buttonStyle(.borderedProminent)
                            .disabled(search.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                    }
                    HStack(spacing: 10) {
                        Text("搜索方式")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                        Picker("搜索方式", selection: $searchMode) {
                            Text("名称 / 智能").tag(WorkshopBrowseSearchMode.smart)
                            Text("按模组 ID").tag(WorkshopBrowseSearchMode.exactID)
                        }
                        .pickerStyle(.segmented)
                        .frame(maxWidth: 230)
                        Spacer()
                    }
                }
                HStack {
                    Picker("排序", selection: $order) {
                        Text("本周热门").tag(SteamWorkshopRequests.Order.trend)
                        Text("订阅最多").tag(SteamWorkshopRequests.Order.subscribed)
                        Text("最新发布").tag(SteamWorkshopRequests.Order.recent)
                        if order == .search {
                            Text("搜索结果").tag(SteamWorkshopRequests.Order.search)
                        }
                    }
                    Spacer()
                    Picker("列数", selection: $columns) {
                        Text("双列").tag(2)
                        Text("三列").tag(3)
                    }
                    .pickerStyle(.segmented)
                    .frame(maxWidth: 160)
                }

                if let idLookupBanner {
                    HStack(spacing: 8) {
                        Label(idLookupBanner, systemImage: "number.circle.fill")
                            .font(.caption.weight(.medium))
                            .foregroundStyle(.cyan)
                        Spacer()
                        if canFallbackToKeyword {
                            Button("改按名称搜索") {
                                forceKeywordSearch = true
                                searchMode = .smart
                            }
                            .font(.caption)
                            .buttonStyle(.bordered)
                        }
                    }
                    .padding(.horizontal, 10)
                    .padding(.vertical, 7)
                    .background(Color.cyan.opacity(0.14), in: RoundedRectangle(cornerRadius: 8))
                }

                LazyVGrid(columns: grid, spacing: 10) {
                    ForEach(items) { item in
                        NavigationLink(value: WorkshopRoute.details(item)) {
                            VStack(alignment: .leading, spacing: 5) {
                                StS2WorkshopCover(item: item)
                                Text(item.title)
                                    .font(.subheadline.weight(.semibold))
                                    .lineLimit(2)
                                HStack(spacing: 6) {
                                    if let comments = item.publicCommentCount {
                                        Label(formatCompactCount(comments), systemImage: "bubble.left")
                                            .foregroundStyle(.secondary)
                                    }
                                    if item.subscriptions > 0 {
                                        Label(formatCompactCount(Int(item.subscriptions)), systemImage: "person.2")
                                            .foregroundStyle(.secondary)
                                    }
                                    if item.hasHighNegativeRatio {
                                        Label("差评多", systemImage: "exclamationmark.triangle.fill")
                                            .foregroundStyle(.orange)
                                    }
                                }
                                .font(.caption2)
                                .lineLimit(1)
                                Text("ID: \(item.id)")
                                    .font(.caption2.monospaced())
                                    .foregroundStyle(.tertiary)
                                    .lineLimit(1)
                                if workshop.isSubscribed(item) && workshop.isOnDisk(item) {
                                    Label("已订阅 · 已安装", systemImage: "checkmark.circle.fill").foregroundStyle(.green)
                                } else if workshop.isSubscribed(item) {
                                    Label("已订阅", systemImage: "checkmark.circle.fill").foregroundStyle(.green)
                                } else if workshop.isOnDisk(item) {
                                    Label("本地已保留", systemImage: "internaldrive").foregroundStyle(.secondary)
                                } else {
                                    Label(item.isCollection ? "合集" : "查看详情", systemImage: item.isCollection ? "square.stack" : "chevron.right")
                                        .foregroundStyle(.secondary)
                                }
                            }
                            .font(.caption)
                            .padding(8)
                            .frame(maxWidth: .infinity, alignment: .leading)
                            .background(.thinMaterial, in: RoundedRectangle(cornerRadius: 10))
                        }
                        .buttonStyle(.plain)
                    }
                }

                if loading {
                    ProgressView().frame(maxWidth: .infinity).padding()
                } else if let failure {
                    VStack(alignment: .leading, spacing: 8) {
                        Text(failure).font(.footnote).foregroundStyle(.orange)
                        HStack(spacing: 10) {
                            Button("重试") { Task { await load(reset: page == 0) } }
                                .buttonStyle(.bordered)
                            if canFallbackToKeyword {
                                Button("改按名称关键词搜索") {
                                    forceKeywordSearch = true
                                    searchMode = .smart
                                }
                                .buttonStyle(.borderedProminent)
                            }
                        }
                    }
                } else if items.count < total {
                    Button("加载更多") { Task { await load(reset: false) } }
                        .buttonStyle(.bordered)
                        .frame(maxWidth: .infinity)
                } else if items.isEmpty && page > 0 {
                    Text("没有找到相关模组。").foregroundStyle(.secondary)
                }
                if total > 0 {
                    Text("已显示 \(items.count) / \(total)").font(.caption).foregroundStyle(.secondary)
                }
            }
            .padding()
        }
        .onChange(of: search) { text in
            if text.isEmpty && order == .search {
                order = .trend
                submittedSearch = ""
                idLookupBanner = nil
                canFallbackToKeyword = false
                forceKeywordSearch = false
            }
        }
        .task(id: "\(order.rawValue)|\(searchMode.rawValue)|\(forceKeywordSearch)|\(submittedSearch)") {
            await load(reset: true)
        }
    }

    private func submitSearch() {
        let trimmed = search.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
        searchFocused = false
        forceKeywordSearch = false
        submittedSearch = trimmed
        order = .search
    }

    private func load(reset: Bool) async {
        if order == .search && submittedSearch.isEmpty { return }
        guard reset || !loading else { return }
        let req = UUID()
        requestID = req
        if reset {
            items = []
            total = 0
            page = 0
            idLookupBanner = nil
            canFallbackToKeyword = false
        }
        loading = true
        failure = nil
        defer { if requestID == req { loading = false } }

        do {
            if order == .search && reset {
                let parsedID = StS2WorkshopModel.extractWorkshopIDQuery(submittedSearch)
                let shouldLookupByID = (searchMode == .exactID) || (!forceKeywordSearch && parsedID != nil)
                if shouldLookupByID {
                    guard let wid = parsedID else {
                        failure = "请输入有效的工坊数字 ID（6~14 位，如 3737335127）或包含 ?id= 的 Steam 工坊链接。"
                        canFallbackToKeyword = false
                        page = 1
                        return
                    }
                    let outcome = try await workshop.lookupByID(wid)
                    try Task.checkCancellation()
                    guard requestID == req else { return }
                    page = 1
                    switch outcome {
                    case .found(let found):
                        items = [found]
                        total = 1
                        idLookupBanner = "已按工坊 ID \(wid) 精准查找到模组"
                        canFallbackToKeyword = (searchMode == .smart)
                    case .wrongApp(let appID, let title):
                        items = []
                        total = 0
                        failure = "工坊 ID \(wid)（「\(title)」）属于其他游戏（AppID \(appID)），并非《杀戮尖塔2》（2868840）模组。"
                        canFallbackToKeyword = false
                    case .notFound:
                        items = []
                        total = 0
                        failure = "未找到工坊 ID 为 \(wid) 的模组（可能已被作者删除、设为私密或 ID 输入有误）。"
                        canFallbackToKeyword = (searchMode == .smart)
                    }
                    return
                }
            }

            let next = page + 1
            let result = try await workshop.browse(order: order, text: submittedSearch, page: next)
            try Task.checkCancellation()
            guard requestID == req else { return }
            var known = Set(items.map(\.id))
            items += result.items.filter { known.insert($0.id).inserted }
            total = result.items.isEmpty ? items.count : result.total
            page = next
        } catch is CancellationError {
        } catch {
            guard requestID == req else { return }
            failure = (error as? LocalizedError)?.errorDescription ?? SteamSignIn.message(error)
        }
    }
}

private struct StS2WorkshopCover: View {
    let item: SteamWorkshopItem

    var body: some View {
        RoundedRectangle(cornerRadius: 6)
            .fill(Color(uiColor: .tertiarySystemFill))
            .aspectRatio(16.0 / 9.0, contentMode: .fit)
            .overlay {
                GeometryReader { geo in
                    AsyncImage(url: item.normalizedPreviewURL) { image in
                        image.resizable().scaledToFill()
                    } placeholder: {
                        Image(systemName: "square.stack.3d.up").foregroundStyle(.secondary)
                    }
                    .frame(width: geo.size.width, height: geo.size.height)
                }
            }
            .clipShape(RoundedRectangle(cornerRadius: 6))
    }
}

private struct StS2WorkshopDependencyRow: View {
    let item: SteamWorkshopItem
    let isIndirect: Bool
    let onOpenDetails: ((SteamWorkshopItem) -> Void)?
    @ObservedObject private var workshop = StS2WorkshopModel.shared
    @ObservedObject private var steam = StS2SteamAccount.shared

    private var isSubscribed: Bool { workshop.isSubscribed(item) }
    private var isOnDisk: Bool { workshop.isOnDisk(item) }
    private var needsUpdate: Bool { isOnDisk && workshop.record.needsUpdate(item) }
    private var isBusy: Bool {
        if workshop.changing.contains(item.id) { return true }
        if case .queued = workshop.jobs[item.id] { return true }
        if case .active = workshop.jobs[item.id] { return true }
        return false
    }

    var body: some View {
        HStack(alignment: .center, spacing: 10) {
            if let onOpenDetails {
                Button {
                    onOpenDetails(item)
                } label: {
                    infoBlock
                }
                .buttonStyle(.plain)
            } else {
                infoBlock
            }

            Spacer(minLength: 6)
            trailingControl
        }
        .padding(.vertical, 3)
    }

    private var infoBlock: some View {
        HStack(alignment: .center, spacing: 10) {
            AsyncImage(url: item.normalizedPreviewURL) { image in
                image.resizable().scaledToFill()
            } placeholder: {
                Image(systemName: "square.stack.3d.up").foregroundStyle(.secondary)
            }
            .frame(width: 46, height: 46)
            .background(Color(uiColor: .tertiarySystemFill))
            .clipShape(RoundedRectangle(cornerRadius: 7))

            VStack(alignment: .leading, spacing: 3) {
                HStack(spacing: 5) {
                    Text(item.title)
                        .font(.subheadline.weight(.semibold))
                        .foregroundStyle(.primary)
                        .lineLimit(2)
                    if isIndirect {
                        Text("间接前置")
                            .font(.caption2.weight(.semibold))
                            .padding(.horizontal, 5)
                            .padding(.vertical, 1)
                            .background(Color.purple.opacity(0.22), in: Capsule())
                            .foregroundStyle(.purple)
                    }
                }
                HStack(spacing: 8) {
                    Text("工坊 ID: \(item.id)")
                        .font(.caption2.monospaced())
                        .foregroundStyle(.secondary)
                    if let comments = item.publicCommentCount {
                        Label("\(formatCompactCount(comments))", systemImage: "bubble.left")
                            .font(.caption2)
                            .foregroundStyle(.secondary)
                    }
                }
                if case .active(let progress) = workshop.jobs[item.id] {
                    ProgressView(value: progress.fraction)
                    Text(progress.totalBytes > 0
                         ? "下载中 \(Int(progress.fraction * 100))% · \(formatBytes(progress.totalBytes))"
                         : "准备下载中…")
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                        .monospacedDigit()
                } else if case .queued = workshop.jobs[item.id] {
                    Text("已加入下载队列…")
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                } else if case .failed(let msg) = workshop.jobs[item.id] {
                    Text(msg)
                        .font(.caption2)
                        .foregroundStyle(.orange)
                        .lineLimit(2)
                } else if item.fileSize > 0 {
                    Text(formatBytes(item.fileSize))
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                }
            }
            if onOpenDetails != nil {
                Image(systemName: "chevron.right")
                    .font(.caption2.weight(.semibold))
                    .foregroundStyle(.tertiary)
            }
        }
        .contentShape(Rectangle())
    }

    @ViewBuilder
    private var trailingControl: some View {
        if isBusy {
            ProgressView()
                .frame(minWidth: 64)
        } else if isSubscribed && isOnDisk && !needsUpdate {
            VStack(alignment: .trailing, spacing: 2) {
                StS2WorkshopSubscribedBadge(text: "已订阅", color: .green)
                Text("已安装")
                    .font(.caption2)
                    .foregroundStyle(.green)
            }
        } else if isSubscribed {
            VStack(alignment: .trailing, spacing: 4) {
                StS2WorkshopSubscribedBadge(text: "已订阅", color: .green)
                if item.downloadable {
                    Button(needsUpdate ? "更新" : "下载") {
                        workshop.download(item)
                    }
                    .font(.caption.weight(.semibold))
                    .buttonStyle(.bordered)
                    .disabled(!steam.workshopReady)
                }
            }
        } else if item.downloadable {
            Button {
                Task { await workshop.subscribe(item) }
            } label: {
                Label("安装前置", systemImage: "plus.circle.fill")
                    .font(.caption.weight(.semibold))
            }
            .buttonStyle(.borderedProminent)
            .disabled(!steam.workshopReady)
        } else if item.banned {
            Text("已下架")
                .font(.caption2)
                .foregroundStyle(.orange)
        } else {
            Text("不可下载")
                .font(.caption2)
                .foregroundStyle(.secondary)
        }
    }
}

private struct StS2RequiredItemsSheet: View {
    let mainItem: SteamWorkshopItem
    let resolvedDeps: ResolvedWorkshopDependencies
    let onSubscribeWithDeps: () -> Void
    let onSubscribeOnlyMain: () -> Void
    @Environment(\.dismiss) private var dismiss
    @ObservedObject private var workshop = StS2WorkshopModel.shared
    @ObservedObject private var steam = StS2SteamAccount.shared

    private var allDepItems: [SteamWorkshopItem] {
        resolvedDeps.orderedIDs.compactMap { resolvedDeps.items[$0] }
    }

    private var missingDepItems: [SteamWorkshopItem] {
        allDepItems.filter { dep in
            dep.downloadable && (!workshop.isSubscribed(dep) || !workshop.isOnDisk(dep) || workshop.record.needsUpdate(dep))
        }
    }

    var body: some View {
        NavigationStack {
            VStack(spacing: 0) {
                List {
                    Section {
                        Text("「\(mainItem.title)」需要以下前置模组才能正常运行。已订阅的前置会显示绿色已订阅标记，未安装的可在此直接订阅并下载。")
                            .font(.callout)
                            .foregroundStyle(.secondary)
                    }

                    Section("所需前置物品（\(resolvedDeps.orderedIDs.count)）") {
                        ForEach(resolvedDeps.orderedIDs, id: \.self) { id in
                            if let dep = resolvedDeps.items[id] {
                                StS2WorkshopDependencyRow(
                                    item: dep,
                                    isIndirect: !resolvedDeps.directIDs.contains(id),
                                    onOpenDetails: nil
                                )
                            } else {
                                HStack {
                                    Text("工坊项目 \(id)")
                                        .font(.subheadline)
                                    Spacer()
                                    if workshop.isSubscribedID(id) {
                                        StS2WorkshopSubscribedBadge(text: "已订阅", color: .green)
                                    } else if let url = SteamWorkshopItem(id: id).storeURL {
                                        Link("查看", destination: url)
                                            .font(.caption)
                                    }
                                }
                            }
                        }
                    }
                }

                VStack(spacing: 8) {
                    Button {
                        dismiss()
                        onSubscribeWithDeps()
                    } label: {
                        Label(
                            missingDepItems.isEmpty
                                ? "订阅并下载「\(mainItem.title)」"
                                : "一键订阅并安装全部（含 \(missingDepItems.count) 个前置）",
                            systemImage: "arrow.down.circle.fill"
                        )
                        .frame(maxWidth: .infinity)
                    }
                    .buttonStyle(.borderedProminent)
                    .disabled(!steam.workshopReady)

                    HStack(spacing: 12) {
                        Button("仅订阅当前模组") {
                            dismiss()
                            onSubscribeOnlyMain()
                        }
                        .buttonStyle(.bordered)
                        .frame(maxWidth: .infinity)
                        .disabled(!steam.workshopReady)

                        Button("取消", role: .cancel) {
                            dismiss()
                        }
                        .buttonStyle(.bordered)
                    }
                }
                .padding(.horizontal, 16)
                .padding(.vertical, 10)
                .background(.bar)
            }
            .navigationTitle("需要额外的前置物品")
            .navigationBarTitleDisplayMode(.inline)
        }
        .preferredColorScheme(.dark)
    }
}

private struct StS2WorkshopDetailsView: View {
    let item: SteamWorkshopItem
    let openDetails: (SteamWorkshopItem) -> Void
    @ObservedObject private var workshop = StS2WorkshopModel.shared
    @ObservedObject private var steam = StS2SteamAccount.shared
    @State private var details: SteamWorkshopItem?
    @State private var detailsSettled = false
    @State private var resolvedDeps = ResolvedWorkshopDependencies()
    @State private var loading = false
    @State private var installingDeps = false
    @State private var showRequiredItemsSheet = false
    @State private var copiedID = false
    @State private var failure: String?

    @State private var comments: [SteamWorkshopComment] = []
    @State private var commentsTotal: Int?
    @State private var commentsHasMore = false
    @State private var commentsLoading = false
    @State private var commentsLoadingMore = false
    @State private var commentsError: String?
    @State private var commentsLoadedOnce = false
    @State private var commentsReloadToken = 0

    private static let commentsPageSize = 15

    private var current: SteamWorkshopItem { details ?? item }

    private var effectiveCommentCount: Int? {
        commentsTotal ?? current.publicCommentCount ?? item.publicCommentCount
    }

    private var depItems: [SteamWorkshopItem] {
        resolvedDeps.orderedIDs.compactMap { resolvedDeps.items[$0] }
    }

    private var missingDeps: [SteamWorkshopItem] {
        depItems.filter { dep in
            dep.downloadable && (!workshop.isSubscribed(dep) || !workshop.isOnDisk(dep) || workshop.record.needsUpdate(dep))
        }
    }

    private var unsubscribedDeps: [SteamWorkshopItem] {
        depItems.filter { dep in
            dep.downloadable && !workshop.isSubscribed(dep)
        }
    }

    var body: some View {
        ScrollViewReader { proxy in
            List {
                Section {
                    StS2WorkshopCover(item: current)
                        .frame(maxWidth: 420)
                        .frame(maxWidth: .infinity)
                    Text(current.title).font(.title3.weight(.semibold))
                    HStack(spacing: 8) {
                        Text("工坊 ID: \(current.id)")
                            .font(.caption.monospaced())
                            .foregroundStyle(.secondary)
                        Button {
                            UIPasteboard.general.string = String(current.id)
                            copiedID = true
                        } label: {
                            Label(copiedID ? "已复制" : "复制 ID", systemImage: copiedID ? "checkmark" : "doc.on.doc")
                                .font(.caption2)
                        }
                        .buttonStyle(.bordered)
                    }

                    VStack(alignment: .leading, spacing: 5) {
                        HStack(spacing: 12) {
                            Button {
                                withAnimation {
                                    proxy.scrollTo("workshop-comments-anchor", anchor: .top)
                                }
                            } label: {
                                if let count = effectiveCommentCount {
                                    Label("\(count) 条评论", systemImage: "bubble.left.and.bubble.right")
                                        .foregroundStyle(.cyan)
                                } else {
                                    Label("查看评论", systemImage: "bubble.left")
                                        .foregroundStyle(.cyan)
                                }
                            }
                            .buttonStyle(.plain)
                            if current.subscriptions > 0 {
                                Label("\(formatCompactCount(Int(current.subscriptions))) 订阅", systemImage: "person.2")
                                    .foregroundStyle(.secondary)
                            }
                            if current.totalVotes > 0 {
                                Label("\(formatCompactCount(Int(current.votesUp)))", systemImage: "hand.thumbsup")
                                    .foregroundStyle(.green)
                                Label("\(formatCompactCount(Int(current.votesDown)))", systemImage: "hand.thumbsdown")
                                    .foregroundStyle(current.hasHighNegativeRatio ? .orange : .secondary)
                            }
                        }
                        .font(.caption)

                    let createdText = formatDateShort(current.timeCreated)
                    let updatedText = formatDateShort(current.timeUpdated)
                    if createdText != nil || updatedText != nil {
                        HStack(spacing: 12) {
                            if let createdText {
                                Label("发布 \(createdText)", systemImage: "calendar")
                            }
                            if let updatedText {
                                Label("更新 \(updatedText)", systemImage: "clock.arrow.circlepath")
                            }
                        }
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                    }
                }
                .padding(.vertical, 2)

                if current.banned {
                    Label(
                        current.banReason.isEmpty
                            ? "此模组已被 Steam 封禁或下架，请勿安装来源不明的替代包。"
                            : "此模组已被 Steam 封禁/下架：\(current.banReason)",
                        systemImage: "exclamationmark.octagon.fill"
                    )
                    .font(.caption.weight(.medium))
                    .foregroundStyle(.red)
                } else if current.hasHighNegativeRatio {
                    Label(
                        "此模组差评比例较高（踩 \(current.votesDown) / 赞 \(current.votesUp)），订阅前请务必查看下方评论区，谨防盗传或投毒模组。",
                        systemImage: "exclamationmark.triangle.fill"
                    )
                    .font(.caption.weight(.medium))
                    .foregroundStyle(.orange)
                }

                if current.downloadable {
                    if workshop.changing.contains(current.id) {
                        ProgressView()
                    } else if !workshop.isSubscribed(current) {
                        Button {
                            if !current.isCollection && !missingDeps.isEmpty {
                                showRequiredItemsSheet = true
                            } else {
                                Task { await workshop.subscribe(current) }
                            }
                        } label: {
                            Label(
                                (!current.isCollection && !missingDeps.isEmpty)
                                    ? "订阅并下载（含 \(missingDeps.count) 项前置）"
                                    : "订阅并下载",
                                systemImage: "plus.circle.fill"
                            )
                        }
                        .buttonStyle(.borderedProminent)
                        .disabled(!steam.workshopReady)

                        if !current.isCollection && !resolvedDeps.orderedIDs.isEmpty {
                            if missingDeps.isEmpty {
                                Label("全部 \(resolvedDeps.orderedIDs.count) 个前置依赖已订阅并安装", systemImage: "checkmark.circle.fill")
                                    .font(.caption)
                                    .foregroundStyle(.green)
                            } else {
                                Label("需要 \(resolvedDeps.orderedIDs.count) 个前置依赖（尚有 \(missingDeps.count) 项未安装，点击订阅将引导安装）", systemImage: "puzzlepiece.extension.fill")
                                    .font(.caption)
                                    .foregroundStyle(.orange)
                            }
                        }
                    } else {
                        StS2WorkshopItemStatus(item: current)
                        HStack(spacing: 12) {
                            if workshop.jobs[current.id] == nil && (!workshop.isOnDisk(current) || workshop.record.needsUpdate(current)) {
                                Button(workshop.isOnDisk(current) ? "更新" : "下载") {
                                    workshop.download(current)
                                }
                                .buttonStyle(.borderedProminent)
                            }
                            Button("取消订阅并删除", role: .destructive) {
                                Task { await workshop.unsubscribe(current, remove: true) }
                            }
                            .buttonStyle(.bordered)
                        }
                    }
                }
                let desc = current.description.flatMap { $0.isEmpty ? nil : $0 }
                    ?? (current.summary.isEmpty ? item.summary : current.summary)
                if !desc.isEmpty {
                    Text(desc).font(.callout).textSelection(.enabled)
                }
                if loading { ProgressView("正在读取详情与前置依赖…") }
                if let failure { Text(failure).font(.footnote).foregroundStyle(.orange) }
            }

            if !resolvedDeps.orderedIDs.isEmpty {
                Section {
                    if !missingDeps.isEmpty {
                        Button {
                            Task {
                                installingDeps = true
                                defer { installingDeps = false }
                                await workshop.subscribeAndDownloadAll(missingDeps)
                            }
                        } label: {
                            HStack(spacing: 8) {
                                if installingDeps {
                                    ProgressView()
                                } else {
                                    Image(systemName: "arrow.down.circle.fill")
                                }
                                Text(batchDependencyButtonTitle)
                                    .font(.subheadline.weight(.semibold))
                            }
                        }
                        .buttonStyle(.borderedProminent)
                        .disabled(!steam.workshopReady || installingDeps)
                    }

                    ForEach(resolvedDeps.orderedIDs, id: \.self) { id in
                        if let dep = resolvedDeps.items[id] {
                            StS2WorkshopDependencyRow(
                                item: dep,
                                isIndirect: !current.isCollection && !resolvedDeps.directIDs.contains(id),
                                onOpenDetails: openDetails
                            )
                        } else {
                            HStack {
                                if let url = SteamWorkshopItem(id: id).storeURL {
                                    Link(destination: url) {
                                        Label("工坊项目 \(id)", systemImage: "arrow.up.right.square")
                                    }
                                } else {
                                    Text("工坊项目 \(id)")
                                }
                                Spacer()
                                if workshop.isSubscribedID(id) {
                                    StS2WorkshopSubscribedBadge(text: "已订阅", color: .green)
                                }
                            }
                        }
                    }
                } header: {
                    Text(dependencySectionHeader)
                }
            }

            Section {
                HStack(spacing: 8) {
                    Text("直连读取创意工坊公开评论，可对照辨别盗传、投毒与版本问题")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                    Spacer()
                    Button {
                        commentsReloadToken += 1
                    } label: {
                        Label("刷新", systemImage: "arrow.clockwise")
                            .font(.caption)
                    }
                    .buttonStyle(.bordered)
                    .disabled(commentsLoading || commentsLoadingMore)
                }
                .id("workshop-comments-anchor")

                if (commentsLoading || !detailsSettled) && comments.isEmpty {
                    HStack(spacing: 10) {
                        ProgressView()
                        Text("正在读取创意工坊评论…")
                            .font(.callout)
                            .foregroundStyle(.secondary)
                    }
                    .padding(.vertical, 4)
                } else if let commentsError, comments.isEmpty {
                    VStack(alignment: .leading, spacing: 8) {
                        Label(commentsError, systemImage: "exclamationmark.triangle.fill")
                            .font(.caption)
                            .foregroundStyle(.orange)
                        HStack(spacing: 10) {
                            Button("重试加载评论") {
                                commentsReloadToken += 1
                            }
                            .buttonStyle(.bordered)
                            if let cURL = current.commentsURL {
                                Link(destination: cURL) {
                                    Label("在 Safari 查看评论", systemImage: "safari")
                                        .font(.caption)
                                }
                                .buttonStyle(.bordered)
                            }
                        }
                    }
                    .padding(.vertical, 4)
                } else if comments.isEmpty && commentsLoadedOnce {
                    if let count = effectiveCommentCount, count > 0 {
                        VStack(alignment: .leading, spacing: 6) {
                            Text("Steam 显示共有 \(count) 条评论，但当前未能读取到公开评论内容（可能需要登录网页端查看）。")
                                .font(.caption)
                                .foregroundStyle(.secondary)
                            if let cURL = current.commentsURL {
                                Link(destination: cURL) {
                                    Label("在 Safari 打开评论区", systemImage: "safari")
                                        .font(.caption)
                                }
                            }
                        }
                    } else {
                        Text("暂无公开评论。")
                            .font(.callout)
                            .foregroundStyle(.secondary)
                    }
                } else {
                    ForEach(comments) { comment in
                        commentRow(comment)
                    }

                    if commentsHasMore {
                        Button {
                            Task { await loadComments(reset: false) }
                        } label: {
                            HStack(spacing: 8) {
                                if commentsLoadingMore {
                                    ProgressView()
                                } else {
                                    Image(systemName: "text.bubble")
                                }
                                Text("加载更多评论（已显示 \(comments.count) / \(effectiveCommentCount ?? comments.count)）")
                                    .font(.subheadline)
                            }
                            .frame(maxWidth: .infinity)
                        }
                        .buttonStyle(.bordered)
                        .disabled(commentsLoadingMore)
                    }

                    if let commentsError {
                        HStack(spacing: 8) {
                            Text(commentsError)
                                .font(.caption)
                                .foregroundStyle(.orange)
                            Spacer()
                            Button("重试") {
                                Task { await loadComments(reset: false) }
                            }
                            .font(.caption)
                            .buttonStyle(.bordered)
                        }
                    }
                }
            } header: {
                Text(commentsSectionHeader)
            }

                if let url = current.storeURL {
                    Section("链接") {
                        Link(destination: url) {
                            Label("在 Safari 查看 Steam 创意工坊原页", systemImage: "safari")
                        }
                        if let cURL = current.commentsURL {
                            Link(destination: cURL) {
                                Label("在 Safari 查看完整评论区", systemImage: "bubble.left.and.bubble.right")
                            }
                        }
                    }
                }
            }
        }
        .sheet(isPresented: $showRequiredItemsSheet) {
            StS2RequiredItemsSheet(
                mainItem: current,
                resolvedDeps: resolvedDeps,
                onSubscribeWithDeps: {
                    let batch = missingDeps + [current]
                    Task { await workshop.subscribeAndDownloadAll(batch) }
                },
                onSubscribeOnlyMain: {
                    Task { await workshop.subscribe(current) }
                }
            )
        }
        .task(id: item.id) {
            copiedID = false
            details = nil
            detailsSettled = false
            resolvedDeps = ResolvedWorkshopDependencies()
            comments = []
            commentsTotal = nil
            commentsHasMore = false
            commentsError = nil
            commentsLoadedOnce = false
            await loadDetails()
        }
        .task(id: "\(item.id)|\(detailsSettled)|\(commentsReloadToken)") {
            guard detailsSettled else { return }
            await loadComments(reset: true)
        }
    }

    private func commentRow(_ comment: SteamWorkshopComment) -> some View {
        let isAuthor = comment.hasAuthorBadge || (current.creator != 0 && comment.authorSteamID == current.creator)
        let timeLabel = formatCommentTime(timestamp: comment.timestamp, fallback: comment.timeText)

        return VStack(alignment: .leading, spacing: 5) {
            HStack(alignment: .firstTextBaseline, spacing: 6) {
                Text(comment.author)
                    .font(.subheadline.weight(.semibold))
                    .foregroundStyle(isAuthor ? .green : .primary)
                    .lineLimit(1)
                if isAuthor {
                    Text("作者")
                        .font(.caption2.weight(.semibold))
                        .padding(.horizontal, 6)
                        .padding(.vertical, 1)
                        .background(Color.green.opacity(0.22), in: Capsule())
                        .foregroundStyle(.green)
                }
                Spacer(minLength: 6)
                if !timeLabel.isEmpty {
                    Text(timeLabel)
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                        .monospacedDigit()
                }
            }
            Text(comment.body)
                .font(.callout)
                .foregroundStyle(.primary)
                .textSelection(.enabled)
                .fixedSize(horizontal: false, vertical: true)
        }
        .padding(.vertical, 4)
    }

    private var commentsSectionHeader: String {
        if let count = effectiveCommentCount {
            return "创意工坊评论（\(count) 条）"
        }
        return "创意工坊评论"
    }

    private var dependencySectionHeader: String {
        let total = resolvedDeps.orderedIDs.count
        if current.isCollection {
            return "合集内容（\(total)）"
        }
        if missingDeps.isEmpty {
            return "前置依赖模组（\(total) · 已全部订阅并安装）"
        }
        return "前置依赖模组（\(total) · 待安装 \(missingDeps.count) 项）"
    }

    private var batchDependencyButtonTitle: String {
        if current.isCollection {
            return "一键订阅并安装合集未安装项（\(missingDeps.count) 项）"
        }
        if unsubscribedDeps.isEmpty {
            return "一键下载全部已订阅前置（\(missingDeps.count) 项）"
        }
        return "一键订阅并安装全部缺失前置（\(missingDeps.count) 项）"
    }

    private func loadDetails() async {
        loading = true
        failure = nil
        defer {
            loading = false
            if !detailsSettled { detailsSettled = true }
        }
        await workshop.ensureSubscribedLoaded()
        do {
            let fetched = try await workshop.details(ids: [item.id], full: true)
            if let first = fetched.first {
                details = first
                detailsSettled = true
                resolvedDeps = try await workshop.resolveDependencies(for: first)
            } else {
                detailsSettled = true
            }
        } catch is CancellationError {
        } catch {
            detailsSettled = true
            failure = (error as? LocalizedError)?.errorDescription ?? SteamSignIn.message(error)
        }
    }

    private func loadComments(reset: Bool) async {
        if reset {
            guard !commentsLoading else { return }
            commentsLoading = true
        } else {
            guard !commentsLoading && !commentsLoadingMore && commentsHasMore else { return }
            commentsLoadingMore = true
        }
        commentsError = nil
        defer {
            if reset {
                commentsLoading = false
                commentsLoadedOnce = true
            } else {
                commentsLoadingMore = false
            }
        }

        let targetItem = current
        let start = reset ? 0 : comments.count
        do {
            let page = try await workshop.fetchComments(for: targetItem, start: start, count: Self.commentsPageSize)
            try Task.checkCancellation()
            guard targetItem.id == item.id else { return }
            commentsTotal = page.totalCount
            if reset {
                comments = page.comments
            } else {
                var seen = Set(comments.map(\.id))
                comments.append(contentsOf: page.comments.filter { seen.insert($0.id).inserted })
            }
            commentsHasMore = page.hasMore && comments.count < page.totalCount
        } catch is CancellationError {
        } catch {
            guard targetItem.id == item.id else { return }
            commentsError = (error as? LocalizedError)?.errorDescription ?? SteamSignIn.message(error)
        }
    }
}

// MARK: - Tab 3: Steam Cloud Save Sync (AppID 2868840)

private func formatCloudTimestamp(_ unixSeconds: UInt64) -> String {
    guard unixSeconds > 0 else { return "—" }
    return WorkshopDateFormatters.comment.string(from: Date(timeIntervalSince1970: TimeInterval(unixSeconds)))
}

private struct StS2CloudSyncTabView: View {
    @ObservedObject private var steam = StS2SteamAccount.shared
    @ObservedObject private var cloud = StS2CloudSyncModel.shared
    @State private var showSignIn = false
    @State private var scope: CloudSyncScope = .all
    @State private var confirmPull = false
    @State private var confirmPush = false
    @State private var backupToRestore: SaveBackupSnapshot?
    @State private var showVanillaHistory = false
    @State private var showModdedHistory = false

    private var scopedEntries: [CloudFileEntry] {
        cloud.entries.filter { $0.matches(scope: scope) }
    }

    private var vanillaCore: [CloudFileEntry] {
        scopedEntries.filter { !$0.isModded && !$0.isHistoryRun }
    }

    private var vanillaHistory: [CloudFileEntry] {
        scopedEntries.filter { !$0.isModded && $0.isHistoryRun }
    }

    private var moddedCore: [CloudFileEntry] {
        scopedEntries.filter { $0.isModded && !$0.isHistoryRun }
    }

    private var moddedHistory: [CloudFileEntry] {
        scopedEntries.filter { $0.isModded && $0.isHistoryRun }
    }

    var body: some View {
        List {
            accountSection

            if steam.workshopReady {
                syncControlsSection
                if !vanillaCore.isEmpty || !vanillaHistory.isEmpty {
                    saveCategorySection(
                        title: "原版存档（Vanilla）",
                        core: vanillaCore,
                        history: vanillaHistory,
                        expandHistory: $showVanillaHistory
                    )
                }
                if !moddedCore.isEmpty || !moddedHistory.isEmpty {
                    saveCategorySection(
                        title: "模组存档（Modded）",
                        core: moddedCore,
                        history: moddedHistory,
                        expandHistory: $showModdedHistory
                    )
                }
                if !cloud.loading && scopedEntries.isEmpty {
                    Section("存档比对") {
                        Text("当前范围下未检测到本地或 Steam 云端存档。进入游戏新建存档或点击右上角刷新后即可查看。")
                            .font(.callout)
                            .foregroundStyle(.secondary)
                    }
                }
            }

            if !cloud.backups.isEmpty {
                backupsSection
            }
        }
        .task(id: "\(steam.signedIn)-\(SteamSignIn.accountName ?? "")") {
            cloud.reloadLocalOnly()
            if steam.signedIn {
                await steam.authorizeSlayTheSpire2()
                if steam.workshopReady {
                    await cloud.refresh()
                }
            }
        }
        .sheet(isPresented: $showSignIn) {
            SteamSignInView()
        }
        .alert("从 Steam 云端拉取存档？", isPresented: $confirmPull) {
            Button("取消", role: .cancel) {}
            Button("自动备份并拉取", role: .destructive) {
                cloud.pullFromCloud(scope: scope)
            }
        } message: {
            Text("将使用 PC Steam 云存档覆盖本地「\(scope.title)」中的差异文件。操作前会自动把当前手机存档备份到本地，拉取完成后请立即完全退出并重启游戏。")
        }
        .alert("上传本地存档到 Steam 云端？", isPresented: $confirmPush) {
            Button("取消", role: .cancel) {}
            Button("确认上传") {
                cloud.pushToCloud(scope: scope)
            }
        } message: {
            Text("将把手机本地「\(scope.title)」中的变更文件上传到 Steam 官方云存档（AppID 2868840），PC Steam 启动时会自动同步。建议先在游戏内退回主菜单确保最新进度已保存。")
        }
        .alert("恢复本地存档备份？", isPresented: Binding(
            get: { backupToRestore != nil },
            set: { if !$0 { backupToRestore = nil } }
        )) {
            Button("取消", role: .cancel) { backupToRestore = nil }
            Button("确认恢复", role: .destructive) {
                if let snap = backupToRestore {
                    backupToRestore = nil
                    cloud.restoreBackup(snap)
                }
            }
        } message: {
            if let snap = backupToRestore {
                Text("将把本地存档回滚到 \(WorkshopDateFormatters.comment.string(from: snap.createdAt)) 的备份（共 \(snap.fileCount) 个文件）。当前状态也会先自动备份一份。")
            }
        }
        .alert("Steam 云存档", isPresented: Binding(
            get: { cloud.error != nil },
            set: { if !$0 { cloud.error = nil } }
        )) {
            Button("好", role: .cancel) { cloud.error = nil }
        } message: {
            Text(cloud.error ?? "")
        }
    }

    private var accountSection: some View {
        Section {
            if steam.signedIn {
                HStack {
                    Label(SteamSignIn.accountName ?? "Steam 账号", systemImage: "icloud.fill")
                        .font(.body.weight(.semibold))
                    Spacer()
                    if cloud.changeNumber > 0 {
                        Text("变更号 #\(cloud.changeNumber)")
                            .font(.caption.monospaced())
                            .foregroundStyle(.secondary)
                    }
                }
                if steam.checkingLicense {
                    HStack(spacing: 10) {
                        ProgressView()
                        Text("正在验证《杀戮尖塔2》正版许可…")
                    }
                } else if steam.workshopReady {
                    Label("已连接官方 Steam 云存档（AppID 2868840）", systemImage: "checkmark.seal.fill")
                        .foregroundStyle(.green)
                    if let quota = cloud.quota, quota.maxNumBytes > 0 {
                        let ratio = min(Double(quota.existingBytes) / Double(max(quota.maxNumBytes, 1)), 1.0)
                        VStack(alignment: .leading, spacing: 4) {
                            HStack {
                                Text("云空间配额：\(formatBytes(quota.existingBytes)) / \(formatBytes(quota.maxNumBytes))")
                                    .font(.caption)
                                    .foregroundStyle(.secondary)
                                Spacer()
                                Text("\(quota.existingFiles) / \(quota.maxNumFiles) 个文件")
                                    .font(.caption)
                                    .foregroundStyle(.secondary)
                            }
                            ProgressView(value: ratio)
                                .tint(.cyan)
                        }
                    }
                } else {
                    Button("验证《杀戮尖塔2》正版许可") {
                        Task {
                            await steam.authorizeSlayTheSpire2()
                            if steam.workshopReady {
                                await cloud.refresh()
                            }
                        }
                    }
                }
            } else {
                Button {
                    showSignIn = true
                } label: {
                    Label("登录 Steam 账号以启用云存档同步", systemImage: "person.badge.key.fill")
                }
            }

            if let err = steam.licenseError {
                Label(err, systemImage: "exclamationmark.triangle.fill")
                    .font(.footnote)
                    .foregroundStyle(.orange)
            }
        } header: {
            Text("Steam 云存档连接")
        } footer: {
            Text("与 PC Steam / Steam Deck 官方云存档（AppID 2868840）完全互通。原版存档与模组存档（modded/）独立同步；画质/分辨率设置 settings.save 自动保持各设备独立，不会互相覆盖。")
        }
    }

    private var syncControlsSection: some View {
        let syncedCount = scopedEntries.filter { $0.status == .synced }.count
        let downCount = scopedEntries.filter { $0.status == .cloudOnly || $0.status == .cloudNewer }.count
        let upCount = scopedEntries.filter { $0.status == .localOnly || $0.status == .localNewer }.count
        let conflictCount = scopedEntries.filter { $0.status == .conflict }.count

        return Section {
            HStack(spacing: 10) {
                Text("同步范围")
                    .font(.subheadline)
                    .foregroundStyle(.secondary)
                Spacer()
                Picker("同步范围", selection: $scope) {
                    ForEach(CloudSyncScope.allCases) { item in
                        Text(item.title).tag(item)
                    }
                }
                .pickerStyle(.segmented)
                .frame(maxWidth: 280)
                .disabled(cloud.isBusy)
            }

            if cloud.loading && cloud.entries.isEmpty {
                HStack(spacing: 10) {
                    ProgressView()
                    Text("正在拉取 Steam 云存档目录并校验本地 SHA-1…")
                        .font(.callout)
                }
            } else {
                HStack(spacing: 12) {
                    statChip("已同步 \(syncedCount)", color: .green)
                    if downCount > 0 { statChip("待下载 \(downCount)", color: .cyan) }
                    if upCount > 0 { statChip("待上传 \(upCount)", color: .orange) }
                    if conflictCount > 0 { statChip("时间相近 \(conflictCount)", color: .yellow) }
                    Spacer()
                    if let refreshed = cloud.lastRefreshedAt {
                        Text("比对于 \(WorkshopDateFormatters.comment.string(from: refreshed))")
                            .font(.caption2)
                            .foregroundStyle(.secondary)
                    }
                }
            }

            if cloud.syncing {
                VStack(alignment: .leading, spacing: 6) {
                    HStack {
                        Text(cloud.progressLabel.isEmpty ? "正在同步…" : cloud.progressLabel)
                            .font(.caption)
                            .foregroundStyle(.secondary)
                        Spacer()
                        Button("取消", role: .destructive) {
                            cloud.cancelActiveOperation()
                        }
                        .font(.caption.bold())
                    }
                    ProgressView(value: cloud.progressFraction)
                        .tint(.green)
                }
            }

            if let msg = cloud.lastSyncMessage {
                Label(msg, systemImage: "info.circle.fill")
                    .font(.footnote)
                    .foregroundStyle(.cyan)
            }

            HStack(spacing: 10) {
                Button {
                    cloud.syncSmart(scope: scope)
                } label: {
                    Label("智能双向同步", systemImage: "arrow.triangle.2.circlepath")
                }
                .buttonStyle(.borderedProminent)
                .disabled(cloud.isBusy)

                Button {
                    confirmPull = true
                } label: {
                    Label("从云端拉取", systemImage: "icloud.and.arrow.down")
                }
                .buttonStyle(.bordered)
                .disabled(cloud.isBusy)

                Button {
                    confirmPush = true
                } label: {
                    Label("上传到云端", systemImage: "icloud.and.arrow.up")
                }
                .buttonStyle(.bordered)
                .disabled(cloud.isBusy)
            }
        } header: {
            Text("同步操作")
        } footer: {
            Text("「智能双向同步」自动按最新修改时间合并双向改动（不会误删文件）；覆盖本地前会自动创建本地备份。上传前建议先在游戏里退回主菜单保存。")
        }
    }

    private func saveCategorySection(
        title: String,
        core: [CloudFileEntry],
        history: [CloudFileEntry],
        expandHistory: Binding<Bool>
    ) -> some View {
        Section("\(title)（\(core.count + history.count) 项）") {
            ForEach(core) { entry in
                cloudFileRow(entry)
            }

            if !history.isEmpty {
                let localHist = history.filter { $0.local != nil }.count
                let cloudHist = history.filter { $0.cloud != nil }.count
                let pendingHist = history.filter { $0.status != .synced }.count

                DisclosureGroup(isExpanded: expandHistory) {
                    ForEach(history) { entry in
                        cloudFileRow(entry)
                    }
                } label: {
                    HStack(spacing: 8) {
                        Image(systemName: "clock.arrow.circlepath")
                            .foregroundStyle(.secondary)
                        VStack(alignment: .leading, spacing: 2) {
                            Text("历史战绩记录（\(history.count) 场）")
                                .font(.subheadline.weight(.medium))
                            Text("本地 \(localHist) 场 · 云端 \(cloudHist) 场" + (pendingHist > 0 ? " · 待同步 \(pendingHist) 场" : " · 全部已同步"))
                                .font(.caption)
                                .foregroundStyle(.secondary)
                        }
                        Spacer()
                        statusBadge(
                            pendingHist == 0 ? "已同步" : "待同步 \(pendingHist)",
                            color: pendingHist == 0 ? .green : .cyan
                        )
                    }
                }
            }
        }
    }

    private func cloudFileRow(_ entry: CloudFileEntry) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack(spacing: 8) {
                Text(entry.displayTitle)
                    .font(.subheadline.weight(.semibold))
                Spacer()
                statusBadge(entry.status.label, color: entry.status.color)
            }
            Text(entry.relativePath)
                .font(.caption2.monospaced())
                .foregroundStyle(.secondary)
            VStack(alignment: .leading, spacing: 2) {
                if let local = entry.local {
                    Label("本地：\(formatCloudTimestamp(local.modifiedAt)) · \(formatBytes(local.size))", systemImage: "iphone")
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                } else {
                    Label("本地：无", systemImage: "iphone")
                        .font(.caption2)
                        .foregroundStyle(.tertiary)
                }
                if let remote = entry.cloud {
                    let hostNote = remote.machineName.isEmpty ? "" : " · \(remote.machineName)"
                    Label("云端：\(formatCloudTimestamp(remote.timestamp)) · \(formatBytes(UInt64(remote.rawFileSize)))\(hostNote)", systemImage: "icloud")
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                } else {
                    Label("云端：无", systemImage: "icloud")
                        .font(.caption2)
                        .foregroundStyle(.tertiary)
                }
            }
        }
        .padding(.vertical, 2)
    }

    private var backupsSection: some View {
        Section {
            ForEach(cloud.backups.prefix(5)) { snap in
                HStack {
                    VStack(alignment: .leading, spacing: 2) {
                        Text(WorkshopDateFormatters.comment.string(from: snap.createdAt))
                            .font(.subheadline.weight(.medium))
                        Text("\(snap.fileCount) 个存档文件 · \(formatBytes(snap.totalBytes))")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }
                    Spacer()
                    Button("恢复此备份") {
                        backupToRestore = snap
                    }
                    .buttonStyle(.bordered)
                    .disabled(cloud.isBusy)
                }
            }
        } header: {
            Text("本地自动安全备份（共 \(cloud.backups.count) 份）")
        } footer: {
            Text("每次从 Steam 云端覆盖本地存档前都会自动留存快照（最多保留 8 份），可随时一键回滚。")
        }
    }

    private func statChip(_ text: String, color: Color) -> some View {
        Text(text)
            .font(.caption2.weight(.semibold))
            .padding(.horizontal, 8)
            .padding(.vertical, 3)
            .background(color.opacity(0.20), in: Capsule())
            .foregroundStyle(color)
    }

    private func statusBadge(_ text: String, color: Color) -> some View {
        Text(text)
            .font(.caption2.weight(.semibold))
            .padding(.horizontal, 7)
            .padding(.vertical, 2)
            .background(color.opacity(0.22), in: Capsule())
            .foregroundStyle(color)
    }
}
