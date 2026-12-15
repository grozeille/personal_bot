using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Printing;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace MuseTablet.Muse;

internal sealed record MusePrintResult(
    bool Ok,
    string Message,
    string? PrinterName = null,
    string Paper = "Letter",
    bool Color = true,
    string Orientation = "portrait",
    int Copies = 1);

/// <summary>
/// Impression native Windows (win-x86, zéro dépendance externe) d'images PNG/JPEG/WebP
/// sur l'imprimante physique de la maison (ex. EPSON ET-2980 Series), configurée par défaut
/// en couleur sur feuille US Letter (8.5 × 11 pouces) avec orientation auto et garde-fous enfant.
/// </summary>
internal sealed class MuseImagePrinter
{
    public const int MaxCopiesPerJob = 3;
    private static readonly TimeSpan MinPrintCooldown = TimeSpan.FromSeconds(8);

    private static readonly string[] VirtualPrinterTokens =
    {
        "Microsoft Print to PDF",
        "Microsoft XPS Document Writer",
        "OneNote",
        "PDFCreator",
        "Fax",
        "CutePDF",
        "Foxit PDF",
        "Adobe PDF",
    };

    private readonly object _lock = new();
    private readonly Func<DateTime> _utcNow;
    private readonly Func<IReadOnlyList<string>> _installedPrintersProvider;
    private readonly Action<byte[], string, bool, int, string>? _printExecutorOverride;
    private DateTime _lastPrintUtc = DateTime.MinValue;

    public MuseImagePrinter(
        Func<DateTime>? utcNow = null,
        Func<IReadOnlyList<string>>? installedPrintersProvider = null,
        Action<byte[], string, bool, int, string>? printExecutorOverride = null)
    {
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _installedPrintersProvider = installedPrintersProvider ?? GetSystemInstalledPrinters;
        _printExecutorOverride = printExecutorOverride;
    }

    public static IReadOnlyList<string> GetSystemInstalledPrinters()
    {
        var list = new List<string>();
        try
        {
            foreach (string name in PrinterSettings.InstalledPrinters)
            {
                if (!string.IsNullOrWhiteSpace(name)) list.Add(name.Trim());
            }
        }
        catch
        {
        }
        return list;
    }

    internal static bool IsVirtualPrinter(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        foreach (string tok in VirtualPrinterTokens)
        {
            if (name.Contains(tok, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// Sélectionne l'imprimante physique cible (ignore PDF/XPS/OneNote/Fax).
    /// Priorité : correspondance demandée -> Epson/ET-2980 -> 1re imprimante physique installée.
    /// </summary>
    public string? ResolvePrinterName(string? preferredName = null)
    {
        IReadOnlyList<string> installed = _installedPrintersProvider();
        if (installed.Count == 0) return null;

        if (!string.IsNullOrWhiteSpace(preferredName))
        {
            string pref = preferredName.Trim();
            string? exact = installed.FirstOrDefault(p => string.Equals(p, pref, StringComparison.OrdinalIgnoreCase));
            if (exact is not null) return exact;
            string? partial = installed.FirstOrDefault(p => p.Contains(pref, StringComparison.OrdinalIgnoreCase));
            if (partial is not null) return partial;
        }

        List<string> physical = installed.Where(p => !IsVirtualPrinter(p)).ToList();
        if (physical.Count == 0) return null;

        string? epson = physical.FirstOrDefault(p =>
            p.Contains("EPSON", StringComparison.OrdinalIgnoreCase)
            || p.Contains("ET-2980", StringComparison.OrdinalIgnoreCase));
        return epson ?? physical[0];
    }

    /// <summary>
    /// Calcule le rectangle de dessin ajusté (ratio conservé, centré) dans les bornes de marge de la page.
    /// </summary>
    internal static RectangleF ComputeFitRect(int imageWidth, int imageHeight, RectangleF marginBounds)
    {
        if (imageWidth <= 0 || imageHeight <= 0 || marginBounds.Width <= 0 || marginBounds.Height <= 0)
        {
            return marginBounds;
        }
        float scale = Math.Min(marginBounds.Width / imageWidth, marginBounds.Height / imageHeight);
        float drawW = imageWidth * scale;
        float drawH = imageHeight * scale;
        float x = marginBounds.Left + (marginBounds.Width - drawW) * 0.5f;
        float y = marginBounds.Top + (marginBounds.Height - drawH) * 0.5f;
        return new RectangleF(x, y, drawW, drawH);
    }

    internal static bool ShouldUseLandscape(int imageWidth, int imageHeight) =>
        imageWidth > 0 && imageHeight > 0 && imageWidth > imageHeight * 1.12;

    /// <summary>
    /// Décode n'importe quelle image (PNG, JPEG, WebP, GIF, BMP) via SkiaSharp et la convertit en Bitmap GDI+
    /// avec fond blanc (idéal pour les coloriages / PNG transparents).
    /// </summary>
    internal static Bitmap DecodeImageToWhiteBackgroundBitmap(byte[] imageBytes)
    {
        using SKBitmap? sk = SKBitmap.Decode(imageBytes);
        if (sk is null || sk.Width <= 0 || sk.Height <= 0)
        {
            throw new InvalidDataException("Format d'image invalide ou non décodable.");
        }

        // Compose sur fond blanc pour éviter que les PNG/WebP à fond transparent n'impriment un carré noir
        using var surface = SKSurface.Create(new SKImageInfo(sk.Width, sk.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (surface is null)
        {
            throw new InvalidOperationException("Impossible d'allouer la surface image pour impression.");
        }
        surface.Canvas.Clear(SKColors.White);
        surface.Canvas.DrawBitmap(sk, 0, 0);
        surface.Canvas.Flush();

        using SKImage snapshot = surface.Snapshot();
        using SKPixmap pixmap = snapshot.PeekPixels()
            ?? throw new InvalidOperationException("Impossible de lire les pixels de l'image.");

        var bmp = new Bitmap(sk.Width, sk.Height, PixelFormat.Format32bppPArgb);
        BitmapData data = bmp.LockBits(
            new Rectangle(0, 0, bmp.Width, bmp.Height),
            ImageLockMode.WriteOnly,
            PixelFormat.Format32bppPArgb);
        try
        {
            int rowBytes = sk.Width * 4;
            byte[] rowBuf = new byte[rowBytes];
            for (int y = 0; y < sk.Height; y++)
            {
                IntPtr srcRow = IntPtr.Add(pixmap.GetPixels(), y * pixmap.RowBytes);
                IntPtr dstRow = IntPtr.Add(data.Scan0, y * data.Stride);
                Marshal.Copy(srcRow, rowBuf, 0, rowBytes);
                Marshal.Copy(rowBuf, 0, dstRow, rowBytes);
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return bmp;
    }

    public MusePrintResult PrintImageBytes(
        byte[] imageBytes,
        bool color = true,
        int copies = 1,
        string? title = null,
        string? preferredPrinter = null)
    {
        if (imageBytes is not { Length: > 0 })
        {
            return new MusePrintResult(false, "Aucune image disponible à imprimer.");
        }

        string? printerName = ResolvePrinterName(preferredPrinter);
        if (string.IsNullOrWhiteSpace(printerName))
        {
            return new MusePrintResult(false, "Aucune imprimante physique n'est détectée sur la tablette.");
        }

        int clampedCopies = Math.Clamp(copies, 1, MaxCopiesPerJob);
        DateTime now = _utcNow();
        lock (_lock)
        {
            double elapsed = (now - _lastPrintUtc).TotalSeconds;
            if (elapsed >= 0 && elapsed < MinPrintCooldown.TotalSeconds)
            {
                int waitSec = (int)Math.Ceiling(MinPrintCooldown.TotalSeconds - elapsed);
                return new MusePrintResult(false, $"Une impression vient déjà d'être lancée (attends {waitSec} s).", printerName);
            }
            _lastPrintUtc = now;
        }

        string jobTitle = string.IsNullOrWhiteSpace(title) ? "MuseTablet — Image" : $"MuseTablet — {title.Trim()}";
        if (jobTitle.Length > 64) jobTitle = jobTitle[..64];

        try
        {
            using Bitmap bmp = DecodeImageToWhiteBackgroundBitmap(imageBytes);
            bool landscape = ShouldUseLandscape(bmp.Width, bmp.Height);

            if (_printExecutorOverride is not null)
            {
                _printExecutorOverride(imageBytes, printerName, color, clampedCopies, jobTitle);
            }
            else
            {
                PrintBitmapOnWindows(bmp, printerName, color, clampedCopies, landscape, jobTitle);
            }

            string orientLabel = landscape ? "landscape" : "portrait";
            string colorLabel = color ? "couleur" : "noir et blanc";
            return new MusePrintResult(
                Ok: true,
                Message: $"Impression lancée sur {printerName} ({clampedCopies} copie(s), {colorLabel}, Letter US).",
                PrinterName: printerName,
                Paper: "Letter",
                Color: color,
                Orientation: orientLabel,
                Copies: clampedCopies);
        }
        catch (Exception ex)
        {
            lock (_lock) _lastPrintUtc = DateTime.MinValue;
            return new MusePrintResult(false, $"Échec d'impression sur {printerName} : {ex.Message}", printerName);
        }
    }

    private static void PrintBitmapOnWindows(
        Bitmap bmp,
        string printerName,
        bool color,
        int copies,
        bool landscape,
        string jobTitle)
    {
        using var doc = new PrintDocument
        {
            DocumentName = jobTitle,
            PrintController = new StandardPrintController(), // zéro boîte de dialogue bloquante sur la tablette
        };
        doc.PrinterSettings.PrinterName = printerName;
        if (!doc.PrinterSettings.IsValid)
        {
            throw new InvalidOperationException($"L'imprimante '{printerName}' est indisponible.");
        }
        doc.PrinterSettings.Copies = (short)Math.Clamp(copies, 1, MaxCopiesPerJob);

        // Sélection explicite de la feuille US Letter (8.5 × 11 pouces) + couleur + marges propres ~0,4"
        PaperSize? letter = null;
        foreach (PaperSize ps in doc.PrinterSettings.PaperSizes)
        {
            if (ps.Kind == PaperKind.Letter)
            {
                letter = ps;
                break;
            }
        }
        if (letter is not null)
        {
            doc.DefaultPageSettings.PaperSize = letter;
        }
        doc.DefaultPageSettings.Color = color;
        doc.DefaultPageSettings.Landscape = landscape;
        doc.DefaultPageSettings.Margins = new Margins(40, 40, 40, 40); // 0.40 inch (~10 mm)

        doc.PrintPage += (_, e) =>
        {
            if (e.Graphics is null)
            {
                e.HasMorePages = false;
                return;
            }
            e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            e.Graphics.SmoothingMode = SmoothingMode.HighQuality;
            e.Graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            e.Graphics.CompositingQuality = CompositingQuality.HighQuality;

            RectangleF bounds = e.MarginBounds.Width > 0 && e.MarginBounds.Height > 0
                ? e.MarginBounds
                : e.PageBounds;
            RectangleF dst = ComputeFitRect(bmp.Width, bmp.Height, bounds);
            e.Graphics.DrawImage(bmp, dst);
            e.HasMorePages = false;
        };

        doc.Print();
    }
}
