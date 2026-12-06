import SwiftUI

/// The start screen: the worm crawls out of the bitten apple and the view zooms in on it
/// (assets/worm_eats_apple_*.svg, drawn with the same 120×120 geometry and timing). Plays once, then fades.
struct SplashView: View {
    var onDone: () -> Void
    @Environment(\.colorScheme) private var scheme
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @State private var start = Date()
    @State private var fading = false

    private static let duration = 2.0

    var body: some View {
        TimelineView(.animation(paused: fading)) { timeline in
            let t = timeline.date.timeIntervalSince(start) / Self.duration
            Canvas { ctx, size in draw(&ctx, size: size, t: reduceMotion ? 1 : t) }
        }
        .background(Palette.background)
        .ignoresSafeArea()
        .opacity(fading ? 0 : 1)
        .contentShape(Rectangle())
        .onTapGesture(perform: finish)
        .task {
            start = Date()
            try? await Task.sleep(nanoseconds: UInt64((reduceMotion ? 0.6 : Self.duration * 1.25) * 1_000_000_000))
            finish()
        }
        .accessibilityHidden(true)
    }

    private func finish() {
        guard !fading else { return }
        withAnimation(.easeOut(duration: 0.32)) { fading = true }
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.34) { onDone() }
    }

    private func draw(_ ctx: inout GraphicsContext, size: CGSize, t: Double) {
        let dark = scheme == .dark
        let bg = Palette.background
        let worm = Color(hex: dark ? 0xA98BFF : 0x7C4DFF)
        let ink = Color(hex: dark ? 0x0A84FF : 0x007AFF)
        let appleFill = Color(hex: dark ? 0x172A4D : 0xD9E7FF)
        let leafFill = Color(hex: dark ? 0x24467F : 0x9CC3FF)

        // worm: holds until 12 %, crawls out until 60 %; camera: viewBox zoom between 62 % and 86 %
        let w = Ease.segment(t, 0.12, 0.60, 0.4, 0, 0.6, 1)
        let c = Ease.segment(t, 0.62, 0.86, 0.45, 0, 0.55, 1)
        let vx = -6 * c, vy = 22 * c, vw = 120 + (46 - 120) * c
        let box = min(size.width, size.height) * 0.72            // the 120×120 scene, before zooming
        let k = box / 120 * (120 / vw)

        var scene = ctx
        scene.translateBy(x: (size.width - box) / 2, y: (size.height - box) / 2)
        scene.scaleBy(x: k, y: k)
        scene.translateBy(x: -vx, y: -vy)

        var wormCtx = scene
        wormCtx.translateBy(x: 36 + (-2 - 36) * w, y: 48 + (20 - 48) * w)
        wormCtx.translateBy(x: 60, y: 0)
        wormCtx.scaleBy(x: -0.5, y: 0.5)
        Worm.draw(in: &wormCtx, color: worm, headFill: bg)

        let style = StrokeStyle(lineWidth: 4, lineCap: .round, lineJoin: .round)
        let apple = SVGPath.parse(Worm.apple), leaf = SVGPath.parse(Worm.leaf)
        scene.fill(apple, with: .color(appleFill))
        scene.stroke(apple, with: .color(ink), style: style)
        scene.stroke(SVGPath.parse("M60 42C59 34 60 28 63 24"), with: .color(ink), style: style)
        scene.fill(leaf, with: .color(leafFill))
        scene.stroke(leaf, with: .color(ink), style: style)
    }
}

/// The worm from assets/worm_icon.svg, in its own 120×120 space.
enum Worm {
    static let apple = "M23.713 74.997C26.949 93.812 39.893 108 50 108C55 108 56 105 60 105C64 105 65 108 70 108"
        + "C82 108 98 88 97 64C96 34 70 32 60 42C52.005 34.005 33.783 33.680 26.286 49.203"
        + "C32.971 50.396 37.611 56.534 36.937 63.291C36.263 70.048 30.502 75.147 23.713 74.997Z"
    static let leaf = "M62 30C67 22 77 21 82 25C76 32 68 34 62 30Z"

    static func draw(in ctx: inout GraphicsContext, color: Color, headFill: Color? = nil, weight: CGFloat = 1) {
        func stroke(_ p: Path, _ width: CGFloat) {
            ctx.stroke(p, with: .color(color), style: StrokeStyle(lineWidth: width * weight, lineCap: .round, lineJoin: .round))
        }
        func circle(_ x: CGFloat, _ y: CGFloat, _ r: CGFloat) -> Path {
            Path(ellipseIn: CGRect(x: x - r, y: y - r, width: 2 * r, height: 2 * r))
        }
        for (x, y, r) in [(32, 92, 7), (44, 80, 7), (58, 74, 7), (72, 80, 7), (82, 88, 7), (88, 74, 7), (90, 58, 6)] as [(CGFloat, CGFloat, CGFloat)] {
            stroke(circle(x, y, r), 4)
        }
        let head = circle(96, 38, 17)
        if let headFill { ctx.fill(head, with: .color(headFill)) }      // hides the body behind it
        stroke(head, 5)
        stroke(SVGPath.parse("M90 22C91 16 95 13 100 11"), 3)
        for (x, y, r) in [(101, 10, 2.5), (89, 35, 3.5), (103, 35, 3.5)] as [(CGFloat, CGFloat, CGFloat)] {
            ctx.fill(circle(x, y, r * min(weight, 1.3)), with: .color(color))
        }
        stroke(SVGPath.parse("M82 45L86 44"), 2.5)
        stroke(SVGPath.parse("M106 45L110 44"), 2.5)
        stroke(SVGPath.parse("M91 45Q96 50 101 45"), 2.5)
    }
}

/// The white worm on the brand gradient: the app icon, as a view.
struct WormMark: View {
    var size: CGFloat
    var body: some View {
        Canvas { ctx, s in
            let k = s.width / 120
            ctx.scaleBy(x: k, y: k)
            ctx.translateBy(x: 60, y: 61)
            ctx.scaleBy(x: 0.72, y: 0.72)
            ctx.translateBy(x: -69, y: -53.25)
            Worm.draw(in: &ctx, color: .white, weight: size < 40 ? 1.6 : 1)
        }
        .frame(width: size, height: size)
    }
}

/// Absolute SVG path data with M, L, Q, C and Z, which is all the artwork uses.
enum SVGPath {
    static func parse(_ d: String) -> Path {
        var path = Path()
        var nums: [CGFloat] = []
        var cmd: Character = "M"
        func flush() {
            switch cmd {
            case "M": if nums.count >= 2 { path.move(to: CGPoint(x: nums[0], y: nums[1])) }
            case "L": if nums.count >= 2 { path.addLine(to: CGPoint(x: nums[0], y: nums[1])) }
            case "Q": if nums.count >= 4 { path.addQuadCurve(to: CGPoint(x: nums[2], y: nums[3]), control: CGPoint(x: nums[0], y: nums[1])) }
            case "C": if nums.count >= 6 {
                path.addCurve(to: CGPoint(x: nums[4], y: nums[5]),
                              control1: CGPoint(x: nums[0], y: nums[1]), control2: CGPoint(x: nums[2], y: nums[3]))
            }
            case "Z": path.closeSubpath()
            default: break
            }
            nums.removeAll()
        }
        var token = ""
        func endToken() { if let v = Double(token) { nums.append(CGFloat(v)) }; token = "" }
        for ch in d {
            if "MLQCZ".contains(ch) { endToken(); flush(); cmd = ch; if ch == "Z" { flush(); cmd = " " } }
            else if ch == " " || ch == "," { endToken() }
            else if ch == "-" && !token.isEmpty { endToken(); token = "-" }
            else { token.append(ch) }
        }
        endToken(); flush()
        return path
    }
}

/// SVG keySplines easing (cubic-bezier) between two key times.
enum Ease {
    static func segment(_ t: Double, _ from: Double, _ to: Double, _ x1: Double, _ y1: Double, _ x2: Double, _ y2: Double) -> Double {
        if t <= from { return 0 }
        if t >= to { return 1 }
        let x = (t - from) / (to - from)
        func b(_ u: Double, _ p1: Double, _ p2: Double) -> Double { 3 * (1 - u) * (1 - u) * u * p1 + 3 * (1 - u) * u * u * p2 + u * u * u }
        var lo = 0.0, hi = 1.0, u = x
        for _ in 0..<30 { u = (lo + hi) / 2; if b(u, x1, x2) < x { lo = u } else { hi = u } }
        return b(u, y1, y2)
    }
}
