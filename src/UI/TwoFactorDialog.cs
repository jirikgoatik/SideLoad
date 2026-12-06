using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SideLoad.UI;

/// <summary>Small dialog asking for the six-digit Apple verification code.</summary>
public sealed class TwoFactorDialog : Window
{
    private readonly TextBox _box;
    public string Code => _box.Text.Trim();

    public TwoFactorDialog(string message)
    {
        Title = "Two-factor authentication";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "Panel");
        SetResourceReference(ForegroundProperty, "Text");

        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = "Verification code", FontSize = 18, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock
        {
            Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 14),
            Foreground = (System.Windows.Media.Brush)FindResource("Muted"),
        });
        _box = new TextBox { FontSize = 26, TextAlignment = TextAlignment.Center, MaxLength = 6, FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas") };
        _box.PreviewTextInput += (_, e) => e.Handled = !e.Text.All(char.IsDigit);
        _box.KeyDown += (_, e) => { if (e.Key == Key.Enter && Code.Length == 6) DialogResult = true; };
        panel.Children.Add(_box);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var ok = new Button { Content = "Verify", MinWidth = 100, IsDefault = true };
        ok.Click += (_, _) => { if (Code.Length == 6) DialogResult = true; };
        var cancel = new Button { Content = "Cancel", Style = (Style)FindResource("Secondary"), Margin = new Thickness(10, 0, 0, 0), IsCancel = true };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        Content = panel;
        Loaded += (_, _) => _box.Focus();
    }
}
