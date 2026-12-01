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

// MARK: - Root Hub (Tab 0: Mod Manager, Tab 1: Steam Workshop)

private enum HubTab: Int {
    case mods = 0
    case workshop = 1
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

    init(initialTab: Int, close: @escaping () -> Void) {
        self.close = close
        _tab = State(initialValue: initialTab == 1 ? .workshop : .mods)
    }

    var body: some View {
        NavigationStack(path: $path) {
            VStack(spacing: 0) {
                headerBar
                if modManager.hasPendingRestart {
                    HStack(spacing: 8) {
                        Image(systemName: "arrow.clockwise.circle.fill")
                        Text("模组变更已保存，完全退出并重新启动游戏后生效。")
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
                    if tab == .mods {
                        StS2ModManagerTabView(openWorkshop: { tab = .workshop })
                    } else {
                        StS2WorkshopTabView()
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
                        StS2WorkshopDetailsView(item: item)
                    }
                }
            }
        }
        .preferredColorScheme(.dark)
        .statusBarHidden(true)
        .onAppear { modManager.reload() }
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
                Text("模组管理 (\(modManager.mods.count))").tag(HubTab.mods)
                Text("Steam 创意工坊").tag(HubTab.workshop)
            }
            .pickerStyle(.segmented)
            .frame(maxWidth: 360)

            Spacer()

            Button {
                modManager.reload()
                if tab == .workshop && steam.workshopReady {
                    Task { await workshop.refresh() }
                }
            } label: {
                Image(systemName: "arrow.clockwise")
                    .frame(minWidth: 36, minHeight: 36)
            }
            .buttonStyle(.plain)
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

private struct StS2ModManagerTabView: View {
    let openWorkshop: () -> Void
    @ObservedObject private var manager = StS2ModManagerModel.shared
    @State private var search = ""
    @State private var expandedModId: String?

    private var filteredMods: [DiscoveredMod] {
        let q = search.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard !q.isEmpty else { return manager.mods }
        return manager.mods.filter {
            $0.name.lowercased().contains(q)
                || $0.id.lowercased().contains(q)
                || $0.author.lowercased().contains(q)
        }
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
                TextField("搜索已安装模组名称或 ID", text: $search)
                    .textInputAutocapitalization(.never)
                    .autocorrectionDisabled()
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
            } header: {
                Text("已安装模组（\(filteredMods.count)） · 游戏版本 \(manager.report.gameVersion)")
            }
        }
    }

    private func modRow(_ mod: DiscoveredMod) -> some View {
        let diag = manager.compatInfo(for: mod.id)
        let quarantined = manager.control.quarantined[mod.id] != nil
        let isExpanded = expandedModId == mod.id

        return VStack(alignment: .leading, spacing: 6) {
            HStack(alignment: .center, spacing: 10) {
                VStack(alignment: .leading, spacing: 3) {
                    HStack(spacing: 6) {
                        Text(mod.name).font(.body.weight(.semibold))
                        sourceBadge(mod.isWorkshop ? "工坊" : "本地", color: mod.isWorkshop ? .blue : .gray)
                        if let diag {
                            statusBadge(diag.status)
                        }
                    }
                    HStack(spacing: 8) {
                        Text(mod.id).font(.caption2.monospaced()).foregroundStyle(.secondary)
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
                VStack(alignment: .leading, spacing: 4) {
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

// MARK: - Tab 2: Steam Workshop (Gated by AppID 2868840 Ownership)

private struct StS2WorkshopTabView: View {
    @ObservedObject private var steam = StS2SteamAccount.shared
    @ObservedObject private var workshop = StS2WorkshopModel.shared
    @State private var showSignIn = false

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
                        Label("浏览与搜索创意工坊", systemImage: "magnifyingglass")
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
}

// MARK: - Workshop Browse & Details Views (Adaptive for iPhone & iPad)

private func formatBytes(_ bytes: UInt64) -> String {
    ByteCountFormatter.string(fromByteCount: Int64(clamping: bytes), countStyle: .file)
}

private struct StS2WorkshopItemRow: View {
    let item: SteamWorkshopItem
    @ObservedObject private var workshop = StS2WorkshopModel.shared

    var body: some View {
        HStack(alignment: .top, spacing: 12) {
            AsyncImage(url: URL(string: item.previewURL)) { image in
                image.resizable().scaledToFill()
            } placeholder: {
                Image(systemName: "square.stack.3d.up").foregroundStyle(.secondary)
            }
            .frame(width: 56, height: 56)
            .background(Color(uiColor: .tertiarySystemFill))
            .clipShape(RoundedRectangle(cornerRadius: 8))

            VStack(alignment: .leading, spacing: 4) {
                Text(item.title).font(.body).lineLimit(2)
                StS2WorkshopItemStatus(item: item)
                if !item.summary.isEmpty {
                    Text(item.summary).font(.caption).foregroundStyle(.secondary).lineLimit(2)
                }
            }
        }
        .padding(.vertical, 2)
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
            Text(caption).font(.caption).foregroundStyle(isWarning ? Color.orange : Color.secondary)
        }
    }

    private var caption: String {
        if item.isCollection { return "合集：请点开查看合集内的单个模组" }
        if item.banned { return "已被 Steam 下架" }
        if !item.isContent { return "非模组内容" }
        if workshop.isOnDisk(item) {
            let size = workshop.record.entries[item.id]?.size ?? 0
            let base = size > 0 ? "已安装 · \(formatBytes(size))" : "已安装"
            return workshop.record.needsUpdate(item) ? base + " · 有更新" : base
        }
        return item.fileSize > 0 ? "未下载 · \(formatBytes(item.fileSize))" : "未下载"
    }

    private var isWarning: Bool {
        workshop.record.needsUpdate(item) || item.banned
    }
}

private struct StS2WorkshopBrowseView: View {
    @ObservedObject private var workshop = StS2WorkshopModel.shared
    @AppStorage("sts2WorkshopColumns") private var columns = UIDevice.current.userInterfaceIdiom == .pad ? 3 : 2
    @State private var order: SteamWorkshopRequests.Order = .trend
    @State private var search = ""
    @State private var submittedSearch = ""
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

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 12) {
                HStack {
                    TextField("搜索《杀戮尖塔2》模组", text: $search)
                        .textFieldStyle(.roundedBorder)
                        .focused($searchFocused)
                        .submitLabel(.search)
                        .onSubmit(submitSearch)
                    Button("搜索", action: submitSearch)
                        .buttonStyle(.borderedProminent)
                        .disabled(search.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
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

                LazyVGrid(columns: grid, spacing: 10) {
                    ForEach(items) { item in
                        NavigationLink(value: WorkshopRoute.details(item)) {
                            VStack(alignment: .leading, spacing: 6) {
                                StS2WorkshopCover(item: item)
                                Text(item.title)
                                    .font(.subheadline.weight(.semibold))
                                    .lineLimit(2)
                                if workshop.isOnDisk(item) {
                                    Label("已安装", systemImage: "checkmark.circle.fill").foregroundStyle(.green)
                                } else if workshop.isSubscribed(item) {
                                    Label("已订阅", systemImage: "arrow.down.circle").foregroundStyle(.teal)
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
                    Text(failure).font(.footnote).foregroundStyle(.orange)
                    Button("重试") { Task { await load(reset: page == 0) } }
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
            if text.isEmpty && order == .search { order = .trend }
        }
        .task(id: "\(order.rawValue)|\(submittedSearch)") {
            await load(reset: true)
        }
    }

    private func submitSearch() {
        let trimmed = search.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
        searchFocused = false
        submittedSearch = trimmed
        order = .search
    }

    private func load(reset: Bool) async {
        if order == .search && submittedSearch.isEmpty { return }
        guard reset || !loading else { return }
        let req = UUID()
        requestID = req
        if reset { items = []; total = 0; page = 0 }
        loading = true
        failure = nil
        defer { if requestID == req { loading = false } }

        do {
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
                    AsyncImage(url: URL(string: item.previewURL)) { image in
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

private struct StS2WorkshopDetailsView: View {
    let item: SteamWorkshopItem
    @ObservedObject private var workshop = StS2WorkshopModel.shared
    @ObservedObject private var steam = StS2SteamAccount.shared
    @State private var details: SteamWorkshopItem?
    @State private var dependencies: [UInt64: SteamWorkshopItem] = [:]
    @State private var loading = false
    @State private var failure: String?

    private var current: SteamWorkshopItem { details ?? item }

    var body: some View {
        List {
            Section {
                StS2WorkshopCover(item: current)
                    .frame(maxWidth: 420)
                    .frame(maxWidth: .infinity)
                Text(current.title).font(.title3.weight(.semibold))
                if current.downloadable {
                    if workshop.changing.contains(current.id) {
                        ProgressView()
                    } else if !workshop.isSubscribed(current) {
                        Button {
                            Task { await workshop.subscribe(current) }
                        } label: {
                            Label("订阅并下载", systemImage: "plus.circle.fill")
                        }
                        .buttonStyle(.borderedProminent)
                        .disabled(!steam.workshopReady)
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
                if loading { ProgressView("正在读取详情…") }
                if let failure { Text(failure).font(.footnote).foregroundStyle(.orange) }
            }

            if let childIDs = details?.childIDs, !childIDs.isEmpty {
                Section(current.isCollection ? "合集内容" : "前置依赖模组") {
                    ForEach(childIDs, id: \.self) { id in
                        if let dep = dependencies[id] {
                            NavigationLink(value: WorkshopRoute.details(dep)) {
                                StS2WorkshopItemRow(item: dep)
                            }
                        } else if let url = SteamWorkshopItem(id: id).storeURL {
                            Link(destination: url) {
                                Label("工坊项目 \(id)", systemImage: "arrow.up.right.square")
                            }
                        }
                    }
                }
            }

            if let url = current.storeURL {
                Section("链接") {
                    Link(destination: url) {
                        Label("在 Safari 查看 Steam 创意工坊原页", systemImage: "safari")
                    }
                }
            }
        }
        .task(id: item.id) {
            await loadDetails()
        }
    }

    private func loadDetails() async {
        loading = true
        failure = nil
        defer { loading = false }
        do {
            let fetched = try await workshop.details(ids: [item.id], full: true)
            guard let first = fetched.first else { return }
            details = first
            if let childIDs = first.childIDs, !childIDs.isEmpty {
                let deps = try await workshop.details(ids: childIDs)
                dependencies = Dictionary(deps.map { ($0.id, $0) }, uniquingKeysWith: { a, _ in a })
            }
        } catch is CancellationError {
        } catch {
            failure = (error as? LocalizedError)?.errorDescription ?? SteamSignIn.message(error)
        }
    }
}
