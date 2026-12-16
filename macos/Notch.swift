// Notch for macOS.
//
// Shows a soft orange glow around the screen and a black notch at the top while
// an AI agent is controlling the mouse or keyboard. On a MacBook with a camera
// notch, the overlay stretches sideways out of the real notch, at its height,
// so it covers only menu bar space.
//
// How it knows: agents drive the computer with synthetic events (CGEventPost).
// Every event carries the process that posted it; events from the keyboard and
// trackpad carry none. Notch listens (listen-only, it never changes an event)
// and reacts only to posted events. Typed characters are never stored: Notch
// keeps a count of keys and the name of shortcut combinations, nothing else.
//
// Build: macos/build.sh (needs the Xcode command line tools).

import AppKit
import SwiftUI
import ServiceManagement
import UserNotifications

let accentDefault = NSColor(srgbRed: 1.0, green: 0x9F / 255.0, blue: 0x45 / 255.0, alpha: 1)
let homepage = URL(string: "https://github.com/Nikhil210206/Notch")!
let previewNotification = Notification.Name("io.github.nikhil210206.notch.preview")

func nowMs() -> Double { ProcessInfo.processInfo.systemUptime * 1000 }

// MARK: - Settings

struct Settings {
    var label = "AI is using your computer"
    var accent = accentDefault
    var idleMs: Double = 25000
    var checkForUpdates = true

    /// Optional: ~/Library/Application Support/Notch/settings.json
    /// { "label": "AI is using your computer", "accent": "#FF9F45", "idleSeconds": 25, "checkForUpdates": true }
    static func load() -> Settings {
        var s = Settings()
        let url = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("Notch/settings.json")
        guard let data = try? Data(contentsOf: url),
              let json = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] else { return s }
        if let label = json["label"] as? String, !label.trimmingCharacters(in: .whitespaces).isEmpty {
            s.label = label.trimmingCharacters(in: .whitespaces)
        }
        if let hex = json["accent"] as? String, let color = colorFromHex(hex) { s.accent = color }
        if let idle = json["idleSeconds"] as? Double { s.idleMs = idle * 1000 }
        if let check = json["checkForUpdates"] as? Bool { s.checkForUpdates = check }
        return s
    }

    static func colorFromHex(_ hex: String) -> NSColor? {
        var text = hex.trimmingCharacters(in: .whitespaces)
        if text.hasPrefix("#") { text.removeFirst() }
        guard text.count == 6, let value = UInt32(text, radix: 16) else { return nil }
        return NSColor(srgbRed: CGFloat((value >> 16) & 0xFF) / 255,
                       green: CGFloat((value >> 8) & 0xFF) / 255,
                       blue: CGFloat(value & 0xFF) / 255, alpha: 1)
    }
}

// MARK: - Watching input

/// Listens to the session's input events and keeps only what synthetic
/// (posted) events say the agent is doing.
final class InputWatcher {
    struct Snapshot {
        var active: Bool
        var action: String
        var sinceAction: Double
        var runMs: Double
    }

    var idleMs: Double = 25000
    var paused = false

    private var tap: CFMachPort?
    private var source: CFRunLoopSource?
    private let ownPid = getpid()
    private var pidVerdicts: [pid_t: Bool] = [:]

    private var lastTrigger: Double = -1e12
    private var runStart: Double = 0
    private var action = ""
    private var actionAt: Double = -1e12
    private var typed = 0
    private var typedAt: Double = -1e12
    private var leftDown = false
    private var dragging = false
    private var downPoint = CGPoint.zero
    private var clicks = 0
    private var lastClickAt: Double = -1e12
    private var lastClickPoint = CGPoint.zero

    /// Processes whose posted events are you, not an agent: the system itself,
    /// Universal Control and the Accessibility Keyboard.
    private let trusted: Set<String> = ["WindowServer", "UniversalControl", "universalaccessd", "loginwindow"]

    var isRunning: Bool { tap != nil }

    @discardableResult
    func start() -> Bool {
        stop()
        let types: [CGEventType] = [.leftMouseDown, .leftMouseUp, .rightMouseDown, .otherMouseDown,
                                    .mouseMoved, .leftMouseDragged, .scrollWheel, .keyDown]
        var mask: CGEventMask = 0
        for type in types { mask |= CGEventMask(1) << CGEventMask(type.rawValue) }

        let callback: CGEventTapCallBack = { _, type, event, refcon in
            if let refcon = refcon {
                Unmanaged<InputWatcher>.fromOpaque(refcon).takeUnretainedValue().handle(type: type, event: event)
            }
            return Unmanaged.passUnretained(event)
        }
        guard let tap = CGEvent.tapCreate(tap: .cgSessionEventTap, place: .tailAppendEventTap,
                                          options: .listenOnly, eventsOfInterest: mask,
                                          callback: callback,
                                          userInfo: Unmanaged.passUnretained(self).toOpaque()) else { return false }
        self.tap = tap
        source = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, tap, 0)
        CFRunLoopAddSource(CFRunLoopGetMain(), source, .commonModes)
        CGEvent.tapEnable(tap: tap, enable: true)
        return true
    }

    func stop() {
        if let source = source { CFRunLoopRemoveSource(CFRunLoopGetMain(), source, .commonModes) }
        if let tap = tap { CGEvent.tapEnable(tap: tap, enable: false); CFMachPortInvalidate(tap) }
        tap = nil
        source = nil
    }

    func snapshot() -> Snapshot {
        let now = nowMs()
        return Snapshot(active: !paused && now - lastTrigger < idleMs, action: action,
                        sinceAction: now - actionAt, runMs: now - runStart)
    }

    private func isSynthetic(_ event: CGEvent) -> Bool {
        let pid = pid_t(event.getIntegerValueField(.eventSourceUnixProcessID))
        if pid <= 0 || pid == ownPid { return false }
        if let verdict = pidVerdicts[pid] { return verdict }
        var buffer = [CChar](repeating: 0, count: 4096)
        var name = ""
        if proc_pidpath(pid, &buffer, UInt32(buffer.count)) > 0 {
            name = (String(cString: buffer) as NSString).lastPathComponent
        }
        let verdict = !trusted.contains(name)
        pidVerdicts[pid] = verdict
        return verdict
    }

    private func set(_ text: String, _ now: Double) { action = text; actionAt = now }

    private func trigger(_ now: Double) {
        if now - lastTrigger >= idleMs { runStart = now }
        lastTrigger = now
    }

    fileprivate func handle(type: CGEventType, event: CGEvent) {
        if type == .tapDisabledByTimeout || type == .tapDisabledByUserInput {
            if let tap = tap { CGEvent.tapEnable(tap: tap, enable: true) }
            return
        }
        guard !paused, isSynthetic(event) else { return }
        let now = nowMs()
        let p = event.location
        switch type {
        case .leftMouseDown:
            leftDown = true
            dragging = false
            downPoint = p
            let again = now - lastClickAt < 450 && abs(p.x - lastClickPoint.x) < 8 && abs(p.y - lastClickPoint.y) < 8
            clicks = max(again ? clicks + 1 : 1, Int(event.getIntegerValueField(.mouseEventClickState)))
            lastClickAt = now
            lastClickPoint = p
            set(clicks == 1 ? "Clicking" : clicks == 2 ? "Double-clicking" : "Triple-clicking", now)
            trigger(now)
        case .leftMouseUp:
            leftDown = false
            if dragging {
                dragging = false
                set("Dragging", now)
                trigger(now)
            }
        case .rightMouseDown:
            set("Right-clicking", now)
            trigger(now)
        case .otherMouseDown:
            set("Middle-clicking", now)
            trigger(now)
        case .scrollWheel:
            let dy = event.getIntegerValueField(.scrollWheelEventDeltaAxis1)
            let dx = event.getIntegerValueField(.scrollWheelEventDeltaAxis2)
            set(dy > 0 ? "Scrolling up" : dy < 0 ? "Scrolling down" : dx != 0 ? "Scrolling sideways" : "Scrolling", now)
            trigger(now)
        case .leftMouseDragged:
            if leftDown && (abs(p.x - downPoint.x) > 10 || abs(p.y - downPoint.y) > 10) { dragging = true }
            if dragging {
                set("Dragging", now)
                trigger(now)
            }
        case .mouseMoved:
            // A move never starts a run on its own (mouse jigglers do that).
            if now - lastTrigger < idleMs && now - actionAt > 600 { set("Moving the pointer", now) }
        case .keyDown:
            handleKey(event, now)
        default:
            break
        }
    }

    private func handleKey(_ event: CGEvent, _ now: Double) {
        let code = Int(event.getIntegerValueField(.keyboardEventKeycode))
        if Keys.ignored.contains(code) { return } // F13-F20: keep-awake tools press these
        let flags = event.flags
        let control = flags.contains(.maskControl), option = flags.contains(.maskAlternate)
        let shift = flags.contains(.maskShift), command = flags.contains(.maskCommand)

        if control || option || command {
            var combo = ""
            if control { combo += "\u{2303}" }
            if option { combo += "\u{2325}" }
            if shift { combo += "\u{21E7}" }
            if command { combo += "\u{2318}" }
            set("Pressing " + combo + (Keys.named[code] ?? Keys.characters[code] ?? "a key"), now)
            typed = 0
            trigger(now)
            return
        }
        if let named = Keys.named[code] {
            set("Pressing " + (shift ? "\u{21E7}" : "") + named, now)
            typed = 0
            trigger(now)
            return
        }
        // A character, Space or Delete: count it, never keep it.
        if now - typedAt > 2000 { typed = 0 }
        typed += 1
        typedAt = now
        set(typed == 1 ? "Typing" : "Typing \u{00B7} \(typed) characters", now)
        trigger(now)
    }
}

enum Keys {
    static let ignored: Set<Int> = [0x69, 0x6B, 0x71, 0x6A, 0x40, 0x4F, 0x50, 0x5A]
    static let named: [Int: String] = [
        0x24: "Return", 0x4C: "Enter", 0x30: "Tab", 0x35: "Esc", 0x75: "Forward Delete",
        0x7B: "Left arrow", 0x7C: "Right arrow", 0x7D: "Down arrow", 0x7E: "Up arrow",
        0x73: "Home", 0x77: "End", 0x74: "Page Up", 0x79: "Page Down",
        0x7A: "F1", 0x78: "F2", 0x63: "F3", 0x76: "F4", 0x60: "F5", 0x61: "F6",
        0x62: "F7", 0x64: "F8", 0x65: "F9", 0x6D: "F10", 0x67: "F11", 0x6F: "F12",
    ]
    static let characters: [Int: String] = [
        0x00: "A", 0x0B: "B", 0x08: "C", 0x02: "D", 0x0E: "E", 0x03: "F", 0x05: "G", 0x04: "H",
        0x22: "I", 0x26: "J", 0x28: "K", 0x25: "L", 0x2E: "M", 0x2D: "N", 0x1F: "O", 0x23: "P",
        0x0C: "Q", 0x0F: "R", 0x01: "S", 0x11: "T", 0x20: "U", 0x09: "V", 0x0D: "W", 0x07: "X",
        0x10: "Y", 0x06: "Z", 0x1D: "0", 0x12: "1", 0x13: "2", 0x14: "3", 0x15: "4", 0x17: "5",
        0x16: "6", 0x1A: "7", 0x1C: "8", 0x19: "9", 0x31: "Space", 0x33: "Delete",
        0x18: "=", 0x1B: "-", 0x21: "[", 0x1E: "]", 0x29: ";", 0x27: "'", 0x2A: "\\",
        0x2B: ",", 0x2F: ".", 0x2C: "/", 0x32: "`",
    ]
}

// MARK: - What the overlay shows

final class OverlayModel: ObservableObject {
    @Published var visible = false
    @Published var action = ""
    @Published var time = "0:00"
    @Published var dimmed = false
    let label: String
    let accent: Color

    init(settings: Settings) {
        label = settings.label
        accent = Color(nsColor: settings.accent)
    }
}

/// The camera notch of a MacBook display, when there is one.
struct HardwareNotch {
    var width: CGFloat
    var height: CGFloat

    static func of(_ screen: NSScreen) -> HardwareNotch? {
        guard screen.safeAreaInsets.top > 0,
              let left = screen.auxiliaryTopLeftArea,
              let right = screen.auxiliaryTopRightArea else { return nil }
        let width = screen.frame.width - left.width - right.width
        guard width > 40 else { return nil }
        return HardwareNotch(width: width, height: screen.safeAreaInsets.top)
    }
}

/// A tab hanging from the top edge: flared top corners, rounded bottom corners.
struct NotchShape: Shape {
    var flare: CGFloat = 12
    var radius: CGFloat = 13

    func path(in r: CGRect) -> Path {
        let w = r.width, h = r.height, f = flare, rr = min(radius, h / 2)
        var p = Path()
        p.move(to: CGPoint(x: 0, y: 0))
        p.addLine(to: CGPoint(x: w, y: 0))
        p.addQuadCurve(to: CGPoint(x: w - f, y: f), control: CGPoint(x: w - f, y: 0))
        p.addLine(to: CGPoint(x: w - f, y: h - rr))
        p.addQuadCurve(to: CGPoint(x: w - f - rr, y: h), control: CGPoint(x: w - f, y: h))
        p.addLine(to: CGPoint(x: f + rr, y: h))
        p.addQuadCurve(to: CGPoint(x: f, y: h - rr), control: CGPoint(x: f, y: h))
        p.addLine(to: CGPoint(x: f, y: f))
        p.addQuadCurve(to: CGPoint(x: 0, y: 0), control: CGPoint(x: f, y: 0))
        p.closeSubpath()
        return p
    }
}

/// Four small bars that rise and fall while the agent works.
struct Waveform: View {
    let color: Color
    let running: Bool

    var body: some View {
        TimelineView(.animation(minimumInterval: 1.0 / 30, paused: !running)) { context in
            let t = context.date.timeIntervalSinceReferenceDate
            HStack(spacing: 2) {
                ForEach(0..<4, id: \.self) { i in
                    Capsule().fill(color).frame(width: 2.5, height: barHeight(t, i))
                }
            }
            .frame(height: 12)
        }
    }

    private func barHeight(_ t: Double, _ i: Int) -> CGFloat {
        let phase = (t - Double(i) * 0.15).truncatingRemainder(dividingBy: 1.0)
        return 3 + 9 * CGFloat(0.5 - 0.5 * cos(phase * 2 * Double.pi))
    }
}

/// The soft glow: strongest at each screen edge, fading inward. No hard line.
struct EdgeGlow: View {
    let color: Color
    let size: CGFloat = 56

    private var stops: [Gradient.Stop] {
        let at: [CGFloat] = [0.00, 0.05, 0.12, 0.22, 0.36, 0.55, 0.78, 1.00]
        let alpha: [Double] = [0.60, 0.47, 0.33, 0.21, 0.12, 0.05, 0.016, 0]
        return zip(at, alpha).map { Gradient.Stop(color: color.opacity($0.1), location: $0.0) }
    }

    var body: some View {
        ZStack {
            VStack(spacing: 0) {
                LinearGradient(stops: stops, startPoint: .top, endPoint: .bottom).frame(height: size)
                Spacer(minLength: 0)
                LinearGradient(stops: stops, startPoint: .bottom, endPoint: .top).frame(height: size)
            }
            HStack(spacing: 0) {
                LinearGradient(stops: stops, startPoint: .leading, endPoint: .trailing).frame(width: size)
                Spacer(minLength: 0)
                LinearGradient(stops: stops, startPoint: .trailing, endPoint: .leading).frame(width: size)
            }
        }
    }
}

struct NotchView: View {
    @ObservedObject var model: OverlayModel
    let hardware: HardwareNotch?

    private let white = Color(white: 0.98)
    private let dim = Color.white.opacity(0.4)

    var body: some View {
        if let hardware = hardware { wide(hardware) } else { flat }
    }

    /// How far the overlay reaches out on each side of the camera notch: enough for the label,
    /// and never narrower than the action and timer on the right need.
    static func wing(for label: String) -> CGFloat {
        let font = NSFont.systemFont(ofSize: 12, weight: .medium)
        let text = (label as NSString).size(withAttributes: [.font: font]).width
        // waveform (16) + gap (8) + label + room beside the camera (12)
        return min(max(ceil(text) + 36, 190), 320)
    }

    /// Screens without a camera notch: one row, as on Windows.
    private var flat: some View {
        HStack(spacing: 10) {
            Waveform(color: model.accent, running: model.visible)
            Text(model.label).font(.system(size: 12, weight: .medium)).foregroundColor(white)
            action
            Text(model.time).font(.system(size: 12).monospacedDigit()).foregroundColor(dim)
        }
        .padding(.leading, 16)
        .padding(.trailing, 18)
        .padding(.bottom, 2)
        .frame(height: 32)
        .padding(.horizontal, 12)
        .background(Color(white: 0.043))
        .clipShape(NotchShape(flare: 12, radius: 13))
        .fixedSize()
    }

    /// MacBooks with a camera notch: the overlay stretches sideways out of the real notch and
    /// keeps its height, so it only covers menu bar space and never the screen below.
    /// The waveform and words sit left of the camera; the action and timer sit right of it.
    private func wide(_ hw: HardwareNotch) -> some View {
        let wing = NotchView.wing(for: model.label)
        return HStack(spacing: 0) {
            HStack(spacing: 8) {
                Waveform(color: model.accent, running: model.visible)
                Text(model.label).font(.system(size: 12, weight: .medium)).foregroundColor(white).lineLimit(1)
            }
            .padding(.trailing, 12)
            .frame(width: wing, alignment: .trailing)
            Color.clear.frame(width: hw.width, height: 1)
            HStack(spacing: 8) {
                action
                Spacer(minLength: 0)
                Text(model.time).font(.system(size: 12).monospacedDigit()).foregroundColor(dim)
            }
            .padding(.leading, 12)
            .frame(width: wing, alignment: .leading)
        }
        .padding(.horizontal, 14)
        .frame(height: hw.height)
        .padding(.horizontal, 12)
        .background(Color.black)
        .clipShape(NotchShape(flare: 12, radius: 10))
        .fixedSize()
    }

    /// The current action. It changes in place without a cross-fade, so two actions
    /// never show on top of each other.
    private var action: some View {
        Text(model.action)
            .font(.system(size: 12))
            .foregroundColor(model.accent)
            .lineLimit(1)
            .truncationMode(.tail)
            .transaction { $0.animation = nil }
    }
}

struct OverlayView: View {
    @ObservedObject var model: OverlayModel
    let hardware: HardwareNotch?

    var body: some View {
        ZStack(alignment: .top) {
            EdgeGlow(color: model.accent)
            NotchView(model: model, hardware: hardware)
                .opacity(model.dimmed ? 0.1 : 1)
                .animation(.easeInOut(duration: 0.2), value: model.dimmed)
                .animation(.easeOut(duration: 0.45), value: model.action)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
        .ignoresSafeArea()
        .opacity(model.visible ? 1 : 0)
        .animation(.easeInOut(duration: model.visible ? 0.3 : 0.45), value: model.visible)
    }
}

/// A borderless, click-through window over the whole screen, above the menu bar.
final class OverlayWindow: NSWindow {
    static func make(screen: NSScreen, content: NSView) -> OverlayWindow {
        let window = OverlayWindow(contentRect: screen.frame, styleMask: .borderless, backing: .buffered, defer: false)
        window.isOpaque = false
        window.backgroundColor = .clear
        window.hasShadow = false
        window.level = .screenSaver
        window.ignoresMouseEvents = true
        window.isReleasedWhenClosed = false
        window.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary, .ignoresCycle]
        window.sharingType = .none // keep it out of screenshots, so agents never see it
        window.contentView = content
        window.setFrame(screen.frame, display: false)
        return window
    }

    override var canBecomeKey: Bool { false }
    override var canBecomeMain: Bool { false }
}

// MARK: - Updates

/// Finds out whether a newer Notch is out, and installs it. This is Notch's only network use:
/// it asks GitHub where "latest release" points and reads the version from the answer.
/// Nothing about you or what you type is sent.
enum Updater {
    static let repo = "https://github.com/Nikhil210206/Notch"
    static let current = Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "0"

    /// The newest released version, such as "1.0.2", or nil if GitHub couldn't be asked.
    /// Calls back on the main thread.
    static func latest(_ done: @escaping (String?) -> Void) {
        var request = URLRequest(url: URL(string: repo + "/releases/latest")!, timeoutInterval: 15)
        request.httpMethod = "HEAD"
        request.setValue("Notch/\(current)", forHTTPHeaderField: "User-Agent")
        URLSession.shared.dataTask(with: request) { _, response, _ in
            // GitHub redirects to the release's own page, which ends in its tag: .../releases/tag/v1.0.2
            let url = response?.url?.absoluteString ?? ""
            let version = url.range(of: "/tag/v").map { String(url[$0.upperBound...]) }
            DispatchQueue.main.async { done(version) }
        }.resume()
    }

    static func isNewer(_ version: String?) -> Bool {
        guard let version = version else { return false }
        return version.compare(current, options: .numeric) == .orderedDescending
    }

    /// Downloads a release, puts it in place of this copy and reopens Notch.
    /// Calls back on the main thread with the reason if that fails.
    static func install(_ version: String, failed: @escaping (String) -> Void) {
        let url = URL(string: "\(repo)/releases/download/v\(version)/Notch-macOS.zip")!
        URLSession.shared.downloadTask(with: url) { file, response, error in
            do {
                guard let file = file, (response as? HTTPURLResponse)?.statusCode == 200 else {
                    throw UpdateError(error?.localizedDescription ?? "The download failed.")
                }
                let fm = FileManager.default
                let work = fm.temporaryDirectory.appendingPathComponent("NotchUpdate-\(UUID().uuidString)")
                try fm.createDirectory(at: work, withIntermediateDirectories: true)
                let zip = work.appendingPathComponent("Notch.zip")
                try fm.moveItem(at: file, to: zip)
                try run("/usr/bin/ditto", "-x", "-k", zip.path, work.path)
                let fresh = work.appendingPathComponent("Notch.app")
                guard fm.fileExists(atPath: fresh.appendingPathComponent("Contents/MacOS/Notch").path) else {
                    throw UpdateError("The download has no Notch.app.")
                }
                _ = try? run("/usr/bin/xattr", "-dr", "com.apple.quarantine", fresh.path)
                let app = Bundle.main.bundleURL
                _ = try fm.replaceItemAt(app, withItemAt: fresh)
                DispatchQueue.main.async { relaunch(app) }
            } catch {
                DispatchQueue.main.async { failed(error.localizedDescription) }
            }
        }.resume()
    }

    /// Waits for this copy to quit, then opens the new one.
    private static func relaunch(_ app: URL) {
        let shell = Process()
        shell.executableURL = URL(fileURLWithPath: "/bin/sh")
        shell.arguments = ["-c", "while kill -0 \"$1\" 2>/dev/null; do sleep 0.2; done; open \"$2\" --args --updated",
                           "sh", "\(ProcessInfo.processInfo.processIdentifier)", app.path]
        try? shell.run()
        NSApp.terminate(nil)
    }

    private static func run(_ tool: String, _ args: String...) throws {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: tool)
        process.arguments = args
        try process.run()
        process.waitUntilExit()
        if process.terminationStatus != 0 { throw UpdateError("\(tool) failed.") }
    }
}

struct UpdateError: LocalizedError {
    let errorDescription: String?
    init(_ text: String) { errorDescription = text }
}

// MARK: - App

final class AppDelegate: NSObject, NSApplicationDelegate, UNUserNotificationCenterDelegate {
    private let settings = Settings.load()
    private let watcher = InputWatcher()
    private lazy var model = OverlayModel(settings: settings)
    private var window: OverlayWindow?
    private var hardware: HardwareNotch?
    private var statusItem: NSStatusItem!
    private var statusLine: NSMenuItem!
    private var pauseItem: NSMenuItem!
    private var loginItem: NSMenuItem!
    private var permissionItem: NSMenuItem!
    private var timer: Timer?
    private var ticks = 0
    private var demoStart: Double = 0
    private var demoUntil: Double = -1
    private var pauseUntil: Double = -1
    private var keyboardAllowed = false
    private var updateItem: NSMenuItem!
    private var updateVersion: String?   // a newer version, once one is found
    private var updating = false
    private var updateTimer: Timer?

    private let demoSteps = ["Clicking", "Typing \u{00B7} 42 characters", "Pressing \u{2318}S",
                             "Scrolling down", "Double-clicking", "Thinking\u{2026}"]

    func applicationDidFinishLaunching(_ notification: Notification) {
        watcher.idleMs = settings.idleMs
        buildWindow()
        buildMenu()

        keyboardAllowed = CGPreflightListenEventAccess()
        if !keyboardAllowed { _ = CGRequestListenEventAccess() }
        watcher.start()
        refreshPermissionItem()

        timer = Timer.scheduledTimer(withTimeInterval: 0.1, repeats: true) { [weak self] _ in self?.tick() }
        NotificationCenter.default.addObserver(forName: NSApplication.didChangeScreenParametersNotification,
                                               object: nil, queue: .main) { [weak self] _ in self?.buildWindow() }
        DistributedNotificationCenter.default().addObserver(forName: previewNotification, object: nil,
                                                            queue: .main) { [weak self] _ in self?.preview() }
        if CommandLine.arguments.contains("--demo") { preview() }

        UNUserNotificationCenter.current().delegate = self
        if CommandLine.arguments.contains("--updated") {
            notify("Notch is up to date",
                   keyboardAllowed ? "Updated to version \(Updater.current)."
                       : "Updated to version \(Updater.current). If agent typing doesn't show, turn Notch off and on in Privacy & Security \u{203A} Input Monitoring.")
        }
        if CommandLine.arguments.contains("--update") {
            checkForUpdates(manual: true, install: true)
        } else if settings.checkForUpdates {
            // First check a minute after start, then once a day.
            updateTimer = Timer.scheduledTimer(withTimeInterval: 60, repeats: false) { [weak self] _ in
                self?.checkForUpdates(manual: false)
                self?.updateTimer = Timer.scheduledTimer(withTimeInterval: 24 * 60 * 60, repeats: true) { [weak self] _ in
                    self?.checkForUpdates(manual: false)
                }
            }
        }
    }

    // MARK: Updates

    @objc func checkNow() { checkForUpdates(manual: true) }

    private func checkForUpdates(manual: Bool, install: Bool = false) {
        Updater.latest { [weak self] latest in
            guard let self = self else { return }
            if Updater.isNewer(latest), let latest = latest {
                self.updateVersion = latest
                if !self.updating {
                    self.updateItem.title = "Update to Notch \(latest)"
                    self.updateItem.isHidden = false
                }
                self.showUpdateDot(true)
                if install { self.installUpdate(); return }
                if manual {
                    if self.ask("Notch \(latest) is available", "You have \(Updater.current). Notch restarts in a few seconds.",
                                ok: "Update Now", cancel: "Later") { self.installUpdate() }
                } else if UserDefaults.standard.string(forKey: "notifiedVersion") != latest {
                    // Tell people once per version; the menu item and dot stay until they update.
                    UserDefaults.standard.set(latest, forKey: "notifiedVersion")
                    self.notify("Notch \(latest) is available", "Click to update. Notch restarts in a few seconds.", update: true)
                }
            } else if manual {
                if latest == nil {
                    _ = self.ask("Couldn't check for updates", "Notch couldn't reach GitHub. Check your connection and try again.", ok: "OK")
                } else {
                    _ = self.ask("Notch is up to date", "You have the newest version, \(Updater.current).", ok: "OK")
                }
            }
        }
    }

    @objc func installUpdate() {
        guard let version = updateVersion, !updating else { return }
        updating = true
        updateItem.title = "Updating to \(version)\u{2026}"
        updateItem.action = nil // shows it as disabled while it works
        watcher.stop()
        Updater.install(version) { [weak self] reason in
            guard let self = self else { return }
            NSLog("Notch: update failed: \(reason)")
            self.updating = false
            self.watcher.start()
            self.updateItem.title = "Update to Notch \(version)"
            self.updateItem.action = #selector(self.installUpdate)
            _ = self.ask("Couldn't update Notch", "\(reason)\n\nThe download page will open so you can update it yourself.", ok: "OK")
            NSWorkspace.shared.open(URL(string: Updater.repo + "/releases/latest")!)
        }
    }

    /// A small orange dot beside the menu bar icon while an update is waiting.
    private func showUpdateDot(_ on: Bool) {
        guard let button = statusItem.button else { return }
        statusItem.length = on ? NSStatusItem.variableLength : NSStatusItem.squareLength
        button.imagePosition = on ? .imageLeading : .imageOnly
        button.attributedTitle = on
            ? NSAttributedString(string: "\u{2022}", attributes: [.foregroundColor: settings.accent,
                                                                  .font: NSFont.systemFont(ofSize: 14, weight: .bold)])
            : NSAttributedString(string: "")
    }

    private func ask(_ title: String, _ text: String, ok: String, cancel: String? = nil) -> Bool {
        NSApp.activate(ignoringOtherApps: true)
        let alert = NSAlert()
        alert.messageText = title
        alert.informativeText = text
        alert.addButton(withTitle: ok)
        if let cancel = cancel { alert.addButton(withTitle: cancel) }
        return alert.runModal() == .alertFirstButtonReturn
    }

    private func notify(_ title: String, _ body: String, update: Bool = false) {
        let center = UNUserNotificationCenter.current()
        center.requestAuthorization(options: [.alert]) { granted, _ in
            guard granted else { return }
            let content = UNMutableNotificationContent()
            content.title = title
            content.body = body
            if update { content.userInfo = ["update": true] }
            center.add(UNNotificationRequest(identifier: UUID().uuidString, content: content, trigger: nil))
        }
    }

    func userNotificationCenter(_ center: UNUserNotificationCenter, didReceive response: UNNotificationResponse,
                                withCompletionHandler completionHandler: @escaping () -> Void) {
        let isUpdate = response.notification.request.content.userInfo["update"] != nil
        DispatchQueue.main.async { [weak self] in if isUpdate { self?.installUpdate() } }
        completionHandler()
    }

    func userNotificationCenter(_ center: UNUserNotificationCenter, willPresent notification: UNNotification,
                                withCompletionHandler completionHandler: @escaping (UNNotificationPresentationOptions) -> Void) {
        completionHandler([.banner])
    }

    private func buildWindow() {
        guard let screen = NSScreen.screens.first else { return }
        hardware = HardwareNotch.of(screen)
        let host = NSHostingView(rootView: OverlayView(model: model, hardware: hardware))
        window?.orderOut(nil)
        window = OverlayWindow.make(screen: screen, content: host)
        if model.visible { window?.orderFrontRegardless() }
    }

    private func tick() {
        ticks += 1
        let now = nowMs()
        if watcher.paused && pauseUntil > 0 && now > pauseUntil { resume() }

        // Input Monitoring can be granted while Notch runs: listen again once it is.
        if !keyboardAllowed && ticks % 30 == 0 && CGPreflightListenEventAccess() {
            keyboardAllowed = true
            watcher.start()
            refreshPermissionItem()
        }

        let snap = watcher.snapshot()
        let demo = now < demoUntil
        let show = snap.active || demo
        if show != model.visible {
            model.visible = show
            if show {
                window?.orderFrontRegardless()
            } else {
                DispatchQueue.main.asyncAfter(deadline: .now() + 0.5) { [weak self] in
                    guard let self = self, !self.model.visible else { return }
                    self.window?.orderOut(nil)
                }
            }
        }
        guard show else { return }

        let text: String
        let run: Double
        if demo {
            text = demoSteps[Int((now - demoStart) / 2200) % demoSteps.count]
            run = now - demoStart
        } else {
            text = snap.sinceAction > 3500 || snap.action.isEmpty ? "Thinking\u{2026}" : snap.action
            run = snap.runMs
        }
        if text != model.action { model.action = text }
        let time = format(run)
        if time != model.time { model.time = time }

        if let screen = window?.screen ?? NSScreen.screens.first {
            let mouse = NSEvent.mouseLocation
            // The area the notch covers, plus a margin: the pointer there fades the notch.
            let halfWidth = hardware.map { $0.width / 2 + NotchView.wing(for: model.label) + 40 } ?? 260
            let height = (hardware?.height ?? 32) + 24
            let near = abs(mouse.x - screen.frame.midX) < halfWidth && mouse.y > screen.frame.maxY - height
            if near != model.dimmed { model.dimmed = near }
        }
        if ticks % 20 == 0 { window?.orderFrontRegardless() }
    }

    private func format(_ ms: Double) -> String {
        let s = max(0, Int(ms / 1000))
        return String(format: "%d:%02d", s / 60, s % 60)
    }

    // MARK: Menu bar

    private func buildMenu() {
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        statusItem.button?.image = Icon.menuBar()
        statusItem.button?.toolTip = "Notch"

        let menu = NSMenu()
        updateItem = item("Update", #selector(installUpdate))
        updateItem.isHidden = true
        menu.addItem(updateItem)
        statusLine = NSMenuItem(title: "Watching for AI agents", action: nil, keyEquivalent: "")
        statusLine.isEnabled = false
        menu.addItem(statusLine)
        permissionItem = item("Allow Input Monitoring\u{2026}", #selector(openPrivacy))
        menu.addItem(permissionItem)
        menu.addItem(.separator())
        menu.addItem(item("Show a preview", #selector(preview)))
        pauseItem = item("Pause for 1 hour", #selector(togglePause))
        menu.addItem(pauseItem)
        loginItem = item("Open at Login", #selector(toggleLogin))
        loginItem.state = SMAppService.mainApp.status == .enabled ? .on : .off
        menu.addItem(loginItem)
        menu.addItem(.separator())
        menu.addItem(item("Check for Updates\u{2026}", #selector(checkNow)))
        menu.addItem(item("About Notch \(Updater.current)", #selector(about)))
        menu.addItem(item("Quit Notch", #selector(quit), key: "q"))
        statusItem.menu = menu
    }

    private func item(_ title: String, _ action: Selector, key: String = "") -> NSMenuItem {
        let item = NSMenuItem(title: title, action: action, keyEquivalent: key)
        item.target = self
        return item
    }

    private func refreshPermissionItem() {
        permissionItem?.isHidden = keyboardAllowed
    }

    @objc func preview() {
        demoStart = nowMs()
        demoUntil = demoStart + Double(demoSteps.count) * 2200
    }

    @objc func togglePause() {
        if watcher.paused { resume(); return }
        watcher.paused = true
        pauseUntil = nowMs() + 60 * 60 * 1000
        let until = DateFormatter.localizedString(from: Date().addingTimeInterval(3600), dateStyle: .none, timeStyle: .short)
        statusLine.title = "Paused until \(until)"
        pauseItem.title = "Resume"
    }

    private func resume() {
        watcher.paused = false
        pauseUntil = -1
        statusLine.title = "Watching for AI agents"
        pauseItem.title = "Pause for 1 hour"
    }

    @objc func toggleLogin() {
        do {
            if SMAppService.mainApp.status == .enabled { try SMAppService.mainApp.unregister() }
            else { try SMAppService.mainApp.register() }
        } catch {
            NSLog("Notch: login item: \(error.localizedDescription)")
        }
        loginItem.state = SMAppService.mainApp.status == .enabled ? .on : .off
    }

    @objc func openPrivacy() {
        _ = CGRequestListenEventAccess()
        if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_ListenEvent") {
            NSWorkspace.shared.open(url)
        }
    }

    @objc func about() { NSWorkspace.shared.open(homepage) }

    @objc func quit() {
        watcher.stop()
        NSApp.terminate(nil)
    }
}

// MARK: - Icons

enum Icon {
    static let orange = accentDefault
    static let dark = NSColor(srgbRed: 0.07, green: 0.07, blue: 0.08, alpha: 1)

    /// The menu bar icon: a screen outline with a notch, drawn as a template.
    static func menuBar() -> NSImage {
        let image = NSImage(size: NSSize(width: 18, height: 18), flipped: false) { rect in
            let frame = NSBezierPath(roundedRect: rect.insetBy(dx: 2, dy: 3.5), xRadius: 3, yRadius: 3)
            frame.lineWidth = 1.5
            NSColor.black.setStroke()
            frame.stroke()
            let notch = NSBezierPath(roundedRect: NSRect(x: 6.5, y: rect.maxY - 8, width: 5, height: 5), xRadius: 1.5, yRadius: 1.5)
            NSColor.black.setFill()
            notch.fill()
            return true
        }
        image.isTemplate = true
        return image
    }

    /// The app icon at `pixels` square, as PNG data.
    static func png(_ pixels: Int) -> Data? {
        guard let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: pixels, pixelsHigh: pixels,
                                         bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
                                         colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0) else { return nil }
        NSGraphicsContext.saveGraphicsState()
        NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: rep)
        let s = CGFloat(pixels)
        let tile = NSRect(x: s * 0.1, y: s * 0.1, width: s * 0.8, height: s * 0.8)
        dark.setFill()
        NSBezierPath(roundedRect: tile, xRadius: s * 0.18, yRadius: s * 0.18).fill()

        let inner = tile.insetBy(dx: s * 0.13, dy: s * 0.13)
        let frame = NSBezierPath(roundedRect: inner, xRadius: s * 0.06, yRadius: s * 0.06)
        frame.lineWidth = max(1, s * 0.035)
        NSGraphicsContext.saveGraphicsState()
        let glow = NSShadow()
        glow.shadowColor = orange.withAlphaComponent(0.9)
        glow.shadowBlurRadius = s * 0.06
        glow.shadowOffset = .zero
        glow.set()
        orange.setStroke()
        frame.stroke()
        NSGraphicsContext.restoreGraphicsState()

        let nw = s * 0.24, nh = s * 0.08
        dark.setFill()
        NSBezierPath(roundedRect: NSRect(x: tile.midX - nw / 2, y: inner.maxY - nh, width: nw, height: nh + frame.lineWidth),
                     xRadius: nh * 0.6, yRadius: nh * 0.6).fill()
        NSGraphicsContext.restoreGraphicsState()
        return rep.representation(using: .png, properties: [:])
    }

    /// Writes an .iconset folder; build.sh turns it into Notch.icns.
    static func exportIconset(to path: String) {
        let folder = URL(fileURLWithPath: path)
        try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        for size in [16, 32, 128, 256, 512] {
            if let data = png(size) { try? data.write(to: folder.appendingPathComponent("icon_\(size)x\(size).png")) }
            if let data = png(size * 2) { try? data.write(to: folder.appendingPathComponent("icon_\(size)x\(size)@2x.png")) }
        }
    }
}

// MARK: - Start

let arguments = CommandLine.arguments
if let index = arguments.firstIndex(of: "--export-iconset"), index + 1 < arguments.count {
    Icon.exportIconset(to: arguments[index + 1])
    exit(0)
}

// One copy at a time: opening Notch again shows the preview in the running copy.
if let id = Bundle.main.bundleIdentifier,
   NSRunningApplication.runningApplications(withBundleIdentifier: id).count > 1 {
    DistributedNotificationCenter.default().postNotificationName(previewNotification, object: nil,
                                                                 userInfo: nil, deliverImmediately: true)
    exit(0)
}

let app = NSApplication.shared
let delegate = AppDelegate()
app.delegate = delegate
app.setActivationPolicy(.accessory)
app.run()
