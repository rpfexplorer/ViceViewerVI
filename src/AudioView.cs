using System.Media;
using System.Windows;
using System.Windows.Controls;
using ViceViewerVI.Core;

namespace ViceViewerVI;

// A sound in an audio bank: the bank's bytes and the sound's place in them.
public sealed record SoundRef(Func<byte[]> Read, AdatBank Bank, AdatSound Sound)
{
    public byte[] Wav(out int channels, out int bad)
    {
        var pcm = Bank.Decode(Read(), Sound, out channels, out bad);
        return AdatBank.Wav(pcm, channels, 48000);
    }
}

// An ADAT audio bank opens like a folder: one WAV item per sound.
public sealed class AdatBrowser : IFileBrowser
{
    public List<Node> Load(EntryNode file)
    {
        var data = file.Entry.Archive.ReadDecoded(file.Entry);
        var bank = AdatBank.Parse(data);
        return bank.Sounds.Select(s =>
        {
            var r = new SoundRef(() => data, bank, s);
            string codec = s.IsOpus ? "Opus" : $"codec {s.Codec} (not decoded)";
            var info = new List<KeyValuePair<string, string>>
            {
                new("Sound", $"{codec}, {s.SampleRate:N0} Hz" + (s.Samples > 0 ? $", {s.Samples:N0} samples (all channels)" : "")),
                new("Id", $"0x{s.Id:x8} (bits 0-28 of a name hash)"),
                new("Layout", bank.BlockData >= 0 ? $"channel {s.Channel} of a bank cut in {bank.BlockCount} blocks of {bank.BlockSize / 1024} KB" : "its own data chunk"),
            };
            return (Node)new VirtualItemNode(file, s.Name + ".wav", "Sound, " + codec, 44 + 2 * s.Samples,
                () => r.Wav(out _, out _), info, "id in " + file.Name) { ViewKind = "audio", Tag = r };
        }).ToList();
    }
}

// Plays one sound; Save WAV writes it out.
public sealed class AudioView : DockPanel
{
    readonly SoundPlayer _player = new();
    byte[]? _wav;

    public AudioView(SoundRef r, string name)
    {
        var status = new TextBlock { Text = "Decoding...", Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = Viewers.Res("Dim") };
        var bar = new WrapPanel { Margin = new Thickness(4, 2, 4, 6) };
        var play = Viewers.Tool("", "Play", (_, _) => { if (_wav != null) { _player.Stream = new MemoryStream(_wav); _player.Play(); } }, "Plays the sound");
        var stop = Viewers.Tool("", "Stop", (_, _) => _player.Stop(), "Stops playing");
        var save = Viewers.Tool("", "Save WAV", (_, _) => Save(name), "Saves the sound as a 16-bit WAV file");
        foreach (var b in new[] { play, stop, save }) { b.IsEnabled = false; bar.Children.Add(b); }
        bar.Children.Add(status);
        SetDock(bar, Dock.Top);
        Children.Add(bar);
        Children.Add(new TextBlock());
        Unloaded += (_, _) => _player.Stop();
        Task.Run(() => { var w = r.Wav(out int ch, out int bad); return (w, ch, bad); }).ContinueWith(t => Dispatcher.Invoke(() =>
        {
            if (t.IsFaulted) { status.Text = "Cannot decode: " + t.Exception!.InnerException!.Message; return; }
            var (w, ch, bad) = t.Result;
            _wav = w;
            double sec = (w.Length - 44) / 2.0 / ch / 48000;
            status.Text = $"{(ch == 2 ? "stereo" : "mono")}, 48,000 Hz, {TimeSpan.FromSeconds(sec):m\\:ss\\.ff}" + (bad > 0 ? $", {bad} packets could not be decoded" : "");
            foreach (var b in new[] { play, stop, save }) b.IsEnabled = true;
        }));
    }

    void Save(string name)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog { FileName = name, Filter = "WAV sound (*.wav)|*.wav" };
        if (dlg.ShowDialog() == true) File.WriteAllBytes(dlg.FileName, _wav!);
    }
}
