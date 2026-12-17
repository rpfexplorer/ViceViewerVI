using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;

namespace ViceViewerVI;

// About, with the credits: whose data and code the app uses, each with its link.
public sealed class AboutWindow : Window
{
    public AboutWindow(Window owner)
    {
        Owner = owner; Title = "About Vice Viewer VI"; Width = 620; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; Background = Viewers.Res("Panel");
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        var sp = new StackPanel { Margin = new Thickness(18) };
        sp.Children.Add(Para(new Run("Vice Viewer VI " + typeof(AboutWindow).Assembly.GetName().Version?.ToString(3)) { FontSize = 18, FontWeight = FontWeights.SemiBold }));
        sp.Children.Add(Para(new Run("Browses the RPF9 archives of a PS5 game folder or .zar file. The archive keys and cipher tables are read from the " +
            "game's eboot.bin when it starts; the app holds none. It never writes to the game files.")));
        sp.Children.Add(Para(new Run("Names are shown only when a known string hashes to the entry's 64-bit name hash; the Name source column says " +
            "where the string came from.")));
        sp.Children.Add(Para(new Run("Credits") { FontSize = 15, FontWeight = FontWeights.SemiBold }));
        sp.Children.Add(Para(new Run("File names: "), new Bold(new Run("OpenVI-CE (GTA6-StringsDatabase)")), new LineBreak(),
            Link("https://github.com/OpenVI-CE-Team/GTA6-StringsDatabase"), new LineBreak(),
            new Run("Most of the built-in file names come from this database, built and maintained by OpenVI-CE. " +
                "© 2026 OpenVI-CE. All rights reserved.") { Foreground = Viewers.Res("Dim") }));
        sp.Children.Add(Para(new Run("Opus audio decoding: "), new Bold(new Run("Concentus")), new Run(" (BSD 3-Clause)"), new LineBreak(),
            Link("https://github.com/lostromb/concentus")));
        sp.Children.Add(Para(new Run(".zar block decompression: "), new Bold(new Run("ZstdSharp")), new Run(" (MIT)"), new LineBreak(),
            Link("https://github.com/oleg-st/ZstdSharp")));
        var ok = new Button { Content = "Close", IsDefault = true, IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(16, 4, 16, 4), Margin = new Thickness(0, 6, 0, 0) };
        ok.Click += (_, _) => Close();
        sp.Children.Add(ok);
        Content = sp;
    }

    static TextBlock Para(params Inline[] inlines)
    {
        var t = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10), Foreground = Viewers.Res("Text") };
        t.Inlines.AddRange(inlines);
        return t;
    }

    static Hyperlink Link(string url)
    {
        var h = new Hyperlink(new Run(url)) { NavigateUri = new Uri(url), Foreground = Viewers.Res("Accent") };
        h.RequestNavigate += (_, e) => { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); e.Handled = true; };
        return h;
    }
}
