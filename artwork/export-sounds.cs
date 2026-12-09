// From the repository root: dotnet run --file artwork/export-sounds.cs
using System.Text;

var directory = Directory.CreateDirectory(Path.Combine("SimpleChat", "Assets", "Sounds"));
WriteChime("message.wav", [(784, 0.18), (1047, 0.23)]);
WriteChime("file-request.wav", [(659, 0.17), (659, 0.17), (440, 0.32)]);

void WriteChime(string name, (double Hz, double Seconds)[] notes)
{
    const int rate = 22050;
    var samples = new List<short>();
    foreach (var (hz, seconds) in notes)
    {
        var length = (int)(rate * seconds);
        for (var i = 0; i < length; i++)
        {
            double t = (double)i / rate;
            double envelope = Math.Min(1, t / 0.012) * Math.Exp(-3 * t / seconds)
                * Math.Min(1, (length - i) / (rate * 0.025));
            samples.Add((short)(8500 * envelope * Math.Sin(2 * Math.PI * hz * t)));
        }
        samples.AddRange(new short[rate / 35]);
    }

    using var wav = new BinaryWriter(File.Create(Path.Combine(directory.FullName, name)), Encoding.ASCII);
    wav.Write("RIFF"u8);
    wav.Write(36 + samples.Count * sizeof(short));
    wav.Write("WAVEfmt "u8);
    wav.Write(16); // PCM format chunk
    wav.Write((short)1);
    wav.Write((short)1); // mono
    wav.Write(rate);
    wav.Write(rate * sizeof(short));
    wav.Write((short)sizeof(short));
    wav.Write((short)16);
    wav.Write("data"u8);
    wav.Write(samples.Count * sizeof(short));
    foreach (var sample in samples) wav.Write(sample);
}
