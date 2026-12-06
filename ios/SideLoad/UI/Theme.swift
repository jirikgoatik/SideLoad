import SwiftUI

/// The same Apple system palette the Windows app uses (Theme.cs), following light/dark mode.
enum Palette {
    static let accent = Color(light: 0x007AFF, dark: 0x0A84FF)
    static let good = Color(light: 0x248A3D, dark: 0x30D158)
    static let warn = Color(light: 0xB25000, dark: 0xFFD60A)
    static let bad = Color(light: 0xD70015, dark: 0xFF453A)
    static let muted = Color(light: 0x6E6E73, dark: 0x98989F)
    static let faint = Color(light: 0xAEAEB2, dark: 0x636366)
    static let card = Color(light: 0xFFFFFF, dark: 0xFFFFFF, darkAlpha: 0.07)
    static let cardStroke = Color(light: 0x000000, lightAlpha: 0.07, dark: 0xFFFFFF, darkAlpha: 0.08)
    static let field = Color(light: 0xFFFFFF, dark: 0xFFFFFF, darkAlpha: 0.06)
    static let background = Color(light: 0xF2F2F7, dark: 0x0F0F12)

    static let logo = LinearGradient(colors: [Color(hex: 0x3E8BFF), Color(hex: 0x8E5CFF)], startPoint: .topLeading, endPoint: .bottomTrailing)
    static let iconTile = LinearGradient(colors: [Color(light: 0xDDE6FF, dark: 0x2C3650), Color(light: 0xEADFFF, dark: 0x3B2F57)],
                                         startPoint: .topLeading, endPoint: .bottomTrailing)
}

extension Color {
    init(hex: UInt32, alpha: Double = 1) {
        self.init(.sRGB, red: Double((hex >> 16) & 0xFF) / 255, green: Double((hex >> 8) & 0xFF) / 255,
                  blue: Double(hex & 0xFF) / 255, opacity: alpha)
    }

    init(light: UInt32, lightAlpha: Double = 1, dark: UInt32, darkAlpha: Double = 1) {
        self.init(UIColor { t in
            let (hex, a) = t.userInterfaceStyle == .dark ? (dark, darkAlpha) : (light, lightAlpha)
            return UIColor(red: CGFloat((hex >> 16) & 0xFF) / 255, green: CGFloat((hex >> 8) & 0xFF) / 255,
                           blue: CGFloat(hex & 0xFF) / 255, alpha: a)
        })
    }
}

// MARK: - Liquid Glass

extension View {
    /// Liquid Glass on iOS 26 and later; the flat fill (or material) the app used before on older systems.
    @ViewBuilder
    func liquidGlass<S: Shape, F: ShapeStyle>(in shape: S, tint: Color? = nil, interactive: Bool = false, fallback: F) -> some View {
        if #available(iOS 26.0, *) {
            self.glassEffect(Self.glass(tint: tint, interactive: interactive), in: shape)
        } else {
            self.background(fallback, in: shape)
        }
    }

    @available(iOS 26.0, *)
    private static func glass(tint: Color?, interactive: Bool) -> Glass {
        var g = Glass.regular
        if let tint { g = g.tint(tint) }
        if interactive { g = g.interactive() }
        return g
    }

    /// Apple's own large prominent button: Liquid Glass on iOS 26, filled before.
    @ViewBuilder
    func systemProminentButton() -> some View {
        if #available(iOS 26.0, *) { self.buttonStyle(.glassProminent).controlSize(.large) }
        else { self.buttonStyle(.borderedProminent).controlSize(.large) }
    }

    /// Apple's own large secondary button (a destructive role turns its text red).
    @ViewBuilder
    func systemButton() -> some View {
        if #available(iOS 26.0, *) { self.buttonStyle(.glass).controlSize(.large) }
        else { self.buttonStyle(.bordered).controlSize(.large) }
    }

    /// iOS 26: the tab bar shrinks while scrolling down, like the system apps.
    @ViewBuilder
    func minimizingTabBar() -> some View {
        if #available(iOS 26.0, *) { self.tabBarMinimizeBehavior(.onScrollDown) } else { self }
    }
}

// MARK: - building blocks

/// Rounded card with the hairline stroke, like the PC app's CardBox.
struct Card<Content: View>: View {
    var padding: CGFloat = 16
    @ViewBuilder var content: Content
    var body: some View {
        content
            .padding(padding)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(Palette.card, in: RoundedRectangle(cornerRadius: 14, style: .continuous))
            .overlay(RoundedRectangle(cornerRadius: 14, style: .continuous).stroke(Palette.cardStroke, lineWidth: 1))
    }
}

struct SectionLabel: View {
    let text: String
    var body: some View {
        Text(text.uppercased())
            .font(.system(size: 12, weight: .semibold))
            .kerning(0.4)
            .foregroundStyle(Palette.muted)
            .padding(.leading, 4)
            .padding(.top, 8)
    }
}

/// Primary button (tinted glass on iOS 26) with the 0.97 press scale. Same shape for Sign in and Sign out.
struct PrimaryButtonStyle: ButtonStyle {
    var tint: Color = Palette.accent
    @Environment(\.isEnabled) private var enabled
    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .font(.system(size: 16, weight: .semibold))
            .foregroundStyle(.white)
            .frame(maxWidth: .infinity, minHeight: 50)
            .liquidGlass(in: RoundedRectangle(cornerRadius: 13, style: .continuous), tint: tint.opacity(enabled ? 1 : 0.4),
                         interactive: true, fallback: tint.opacity(enabled ? 1 : 0.4))
            .scaleEffect(configuration.isPressed ? 0.97 : 1)
            .animation(.spring(response: 0.25, dampingFraction: 1), value: configuration.isPressed)
    }
}

struct SecondaryButtonStyle: ButtonStyle {
    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .font(.system(size: 15, weight: .medium))
            .foregroundStyle(Palette.accent)
            .padding(.horizontal, 16).frame(minHeight: 40)
            .liquidGlass(in: Capsule(), tint: Palette.accent.opacity(0.14), interactive: true, fallback: Palette.accent.opacity(0.12))
            .scaleEffect(configuration.isPressed ? 0.96 : 1)
            .animation(.spring(response: 0.25, dampingFraction: 1), value: configuration.isPressed)
    }
}

/// App Store–style "GET"/"REFRESH" pill.
struct PillButtonStyle: ButtonStyle {
    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .font(.system(size: 13, weight: .bold))
            .foregroundStyle(Palette.accent)
            .padding(.horizontal, 14).frame(height: 30)
            .liquidGlass(in: Capsule(), tint: Palette.accent.opacity(0.14), interactive: true, fallback: Palette.accent.opacity(0.12))
            .scaleEffect(configuration.isPressed ? 0.94 : 1)
            .animation(.spring(response: 0.2, dampingFraction: 1), value: configuration.isPressed)
    }
}

/// Rounded app icon, or a gradient tile with the first letter when there's no icon.
struct AppIconView: View {
    let image: UIImage?
    let name: String
    var size: CGFloat = 56
    var body: some View {
        ZStack {
            if let image {
                Image(uiImage: image).resizable().scaledToFill()
            } else {
                Palette.iconTile
                Text(name.prefix(1).uppercased())
                    .font(.system(size: size * 0.42, weight: .semibold, design: .rounded))
                    .foregroundStyle(Palette.accent)
            }
        }
        .frame(width: size, height: size)
        .clipShape(RoundedRectangle(cornerRadius: size * 0.225, style: .continuous))
        .overlay(RoundedRectangle(cornerRadius: size * 0.225, style: .continuous).stroke(Palette.cardStroke, lineWidth: 0.5))
    }
}

struct StatusDot: View {
    let color: Color
    var body: some View { Circle().fill(color).frame(width: 8, height: 8) }
}

/// The brand mark: gradient rounded square with the download arrow.
struct LogoMark: View {
    var size: CGFloat = 28
    var body: some View {
        RoundedRectangle(cornerRadius: size * 0.25, style: .continuous)
            .fill(Palette.logo)
            .frame(width: size, height: size)
            .overlay(Image(systemName: "arrow.down").font(.system(size: size * 0.5, weight: .semibold)).foregroundStyle(.white))
    }
}
