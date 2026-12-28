using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Emulator.Core.Http;
using Emulator.Core.Roblox;

namespace Emulator.App;

/// <summary>
/// The decoded and recoloured bitmaps a <see cref="GuiCanvas"/> is showing.
/// </summary>
/// <remarks>
/// Holds only what the last picture used, so a script cannot fill the memory by going
/// through images. Decoding happens off the window's thread.
/// </remarks>
internal sealed class GuiImages(GuiCanvas canvas)
{
    /// <summary>Longer sides are scaled down to this while decoding, to four megabytes at most.</summary>
    private const int MaxDecoded = 1024;

    /// <summary>WPF cannot multiply a colour into an image, so each pixel is done here.</summary>
    private static readonly TimeSpan RecolourBudget = TimeSpan.FromMilliseconds(12);

    private sealed class Decoded
    {
        public BitmapSource? Bitmap { get; set; }

        public Dictionary<Color, BitmapSource> Recoloured { get; } = [];

        public HashSet<Color> Used { get; } = [];

        public bool Drawn { get; set; }
    }

    private readonly Dictionary<ImageAsset, Decoded> _decoded = [];
    /// <summary>A large image takes 64 MB while it is decoded, so not all of them at once.</summary>
    private readonly SemaphoreSlim _decoding = new(2);

    private readonly Stopwatch _recolouring = new();
    private bool _unfinished;

    public void Begin()
    {
        _recolouring.Reset();
        _unfinished = false;

        foreach (Decoded decoded in _decoded.Values)
        {
            decoded.Drawn = false;
            decoded.Used.Clear();
        }
    }

    public void End()
    {
        foreach ((ImageAsset asset, Decoded decoded) in _decoded.ToList())
        {
            if (!decoded.Drawn)
                _decoded.Remove(asset);

            foreach (Color color in decoded.Recoloured.Keys.Where(color => !decoded.Used.Contains(color)).ToList())
                decoded.Recoloured.Remove(color);
        }

        if (_unfinished)
            canvas.Dispatcher.BeginInvoke(canvas.InvalidateVisual, DispatcherPriority.Background);
    }

    /// <summary>The bitmap in the picture's colour, or null while it is being decoded.</summary>
    public BitmapSource? Find(ImageAssets assets, GuiPicture picture, ImageAsset asset)
    {
        if (!_decoded.TryGetValue(asset, out Decoded? decoded))
        {
            _decoded[asset] = decoded = new Decoded();
            _ = DecodeAsync(assets, picture.Uri, asset, decoded);
        }

        decoded.Drawn = true;

        if (decoded.Bitmap is not { } bitmap)
            return null;

        Color color = Color.FromRgb(
            (byte)Math.Round(picture.Color.R * 255),
            (byte)Math.Round(picture.Color.G * 255),
            (byte)Math.Round(picture.Color.B * 255));

        if (color == Colors.White)
            return bitmap;

        if (!decoded.Recoloured.TryGetValue(color, out BitmapSource? recoloured))
        {
            if (_recolouring.Elapsed > RecolourBudget)
            {
                // The rest next time, so that many colours changing at once slow the picture
                // and not the window.
                _unfinished = true;
                (Color last, recoloured) = decoded.Recoloured.FirstOrDefault();
                decoded.Used.Add(last);
                return recoloured ?? bitmap;
            }

            _recolouring.Start();
            decoded.Recoloured[color] = recoloured = Recolour(bitmap, color);
            _recolouring.Stop();
        }

        decoded.Used.Add(color);
        return recoloured;
    }

    /// <summary>Started on the window's thread, and comes back to it after the decoding.</summary>
    private async Task DecodeAsync(ImageAssets assets, string uri, ImageAsset asset, Decoded decoded)
    {
        await _decoding.WaitAsync();

        try
        {
            decoded.Bitmap = await Task.Run(() => Decode(asset));
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or IOException
            or COMException or ArgumentException or OverflowException or InvalidOperationException)
        {
            assets.Reject(uri, asset, $"the image could not be decoded: {ex.Message}");
        }
        finally
        {
            _decoding.Release();
        }

        canvas.InvalidateVisual();
    }

    private static BitmapSource Decode(ImageAsset asset)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        image.StreamSource = new MemoryStream(asset.Bytes);

        if (asset.Width >= asset.Height && asset.Width > MaxDecoded)
            image.DecodePixelWidth = MaxDecoded;
        else if (asset.Height > MaxDecoded)
            image.DecodePixelHeight = MaxDecoded;

        image.EndInit();

        // One format, so that recolouring has one to deal with.
        var converted = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        var copy = new CachedBitmap(converted, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        copy.Freeze();
        return copy;
    }

    private static BitmapSource Recolour(BitmapSource bitmap, Color color)
    {
        int stride = bitmap.PixelWidth * 4;
        byte[] pixels = new byte[stride * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, stride, 0);

        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = (byte)(pixels[i] * color.B / 255);
            pixels[i + 1] = (byte)(pixels[i + 1] * color.G / 255);
            pixels[i + 2] = (byte)(pixels[i + 2] * color.R / 255);
        }

        var recoloured = BitmapSource.Create(
            bitmap.PixelWidth, bitmap.PixelHeight, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        recoloured.Freeze();
        return recoloured;
    }
}
