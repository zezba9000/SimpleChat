// From the repository root: dotnet run --file artwork/export-icon.cs
#:package Svg.Skia@5.2.5
#:package SkiaSharp.NativeAssets.Linux.NoDependencies@4.151.1

using SkiaSharp;
using Svg.Skia;

using var svg = new SKSvg();
var picture = svg.Load("artwork/icon.svg") ?? throw new InvalidDataException("Couldn't load icon.svg");

byte[] Render(int size)
{
    using var surface = SKSurface.Create(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul));
    var canvas = surface.Canvas;
    canvas.Clear(SKColors.Transparent);
    canvas.Scale(size / picture.CullRect.Width, size / picture.CullRect.Height);
    canvas.DrawPicture(picture);
    using var image = surface.Snapshot();
    using var png = image.Encode(SKEncodedImageFormat.Png, 100);
    return png.ToArray();
}

var assets = Path.Combine("SimpleChat", "Assets");
File.WriteAllBytes(Path.Combine(assets, "icon.png"), Render(512));

// Each ICO entry is rasterized directly from the vector at its native size.
int[] sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256];
var frames = sizes.Select(Render).ToArray();
using var icon = new BinaryWriter(File.Create(Path.Combine(assets, "icon.ico")));
icon.Write((ushort)0);
icon.Write((ushort)1);
icon.Write((ushort)sizes.Length);
var offset = 6 + 16 * sizes.Length;
for (var i = 0; i < sizes.Length; i++)
{
    byte dimension = (byte)(sizes[i] == 256 ? 0 : sizes[i]);
    icon.Write(dimension);
    icon.Write(dimension);
    icon.Write((ushort)0); // palette count, reserved byte
    icon.Write((ushort)1);
    icon.Write((ushort)32);
    icon.Write(frames[i].Length);
    icon.Write(offset);
    offset += frames[i].Length;
}
foreach (var frame in frames) icon.Write(frame);
