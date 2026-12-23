using System.Collections;
using System.Globalization;
using System.Reflection;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Platform;

namespace Avalonia.RbtOs;

/// <summary>
/// Zero-Fontconfig font manager backed exclusively by embedded TrueType font resources
/// (<c>LiberationSans-Regular.ttf</c> and <c>LiberationSans-Bold.ttf</c>).
/// Delegates only stream-based glyph typeface construction to Avalonia.Skia so Skia + HarfBuzz
/// shape and rasterize crisp text without ever invoking libfontconfig or scanning host directories.
/// </summary>
public sealed class RbtOsFontManagerImpl : IFontManagerImpl
{
    public const string DefaultFamily = "Liberation Sans";

    private const string RegularResource = "Avalonia.RbtOs.Fonts.LiberationSans-Regular.ttf";
    private const string BoldResource = "Avalonia.RbtOs.Fonts.LiberationSans-Bold.ttf";

    private readonly IFontManagerImpl _skiaStreamBackend;
    private readonly byte[] _regularBytes;
    private readonly byte[] _boldBytes;
    private readonly IGlyphTypeface _regularTypeface;
    private readonly IGlyphTypeface _boldTypeface;
    private readonly string[] _installedFamilies = new[] { DefaultFamily };

    public RbtOsFontManagerImpl(IFontManagerImpl skiaStreamBackend)
    {
        _skiaStreamBackend = skiaStreamBackend ?? throw new ArgumentNullException(nameof(skiaStreamBackend));
        _regularBytes = LoadEmbeddedFont(RegularResource);
        _boldBytes = LoadEmbeddedFont(BoldResource);

        if (!TryCreateGlyphTypeface(new MemoryStream(_regularBytes, writable: false), FontSimulations.None, out var reg) || reg == null)
            throw new InvalidOperationException($"Failed to load embedded font '{RegularResource}'.");
        if (!TryCreateGlyphTypeface(new MemoryStream(_boldBytes, writable: false), FontSimulations.None, out var bold) || bold == null)
            throw new InvalidOperationException($"Failed to load embedded font '{BoldResource}'.");

        _regularTypeface = reg;
        _boldTypeface = bold;
    }

    public string GetDefaultFontFamilyName() => DefaultFamily;

    public string[] GetInstalledFontFamilyNames(bool checkForUpdates = false) => _installedFamilies;

    public bool TryCreateGlyphTypeface(
        string familyName,
        FontStyle style,
        FontWeight weight,
        FontStretch stretch,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IGlyphTypeface? glyphTypeface)
    {
        // Always serve our embedded Liberation Sans faces — zero Fontconfig lookup.
        glyphTypeface = weight >= FontWeight.SemiBold ? _boldTypeface : _regularTypeface;
        return true;
    }

    public bool TryCreateGlyphTypeface(
        Stream stream,
        FontSimulations fontSimulations,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IGlyphTypeface? glyphTypeface)
    {
        // Stream-based path uses SKTypeface.FromStream directly (never touches Fontconfig).
        return _skiaStreamBackend.TryCreateGlyphTypeface(stream, fontSimulations, out glyphTypeface);
    }

    public bool TryMatchCharacter(
        int codepoint,
        FontStyle fontStyle,
        FontWeight fontWeight,
        FontStretch fontStretch,
        CultureInfo? culture,
        out Typeface typeface)
    {
        var candidate = fontWeight >= FontWeight.SemiBold ? _boldTypeface : _regularTypeface;
        if (candidate.TryGetGlyph((uint)codepoint, out _))
        {
            typeface = new Typeface(DefaultFamily, fontStyle, fontWeight, fontStretch);
            return true;
        }

        if (_regularTypeface.TryGetGlyph((uint)codepoint, out _))
        {
            typeface = new Typeface(DefaultFamily, fontStyle, FontWeight.Normal, fontStretch);
            return true;
        }

        typeface = new Typeface(DefaultFamily, fontStyle, fontWeight, fontStretch);
        return false;
    }

    private static byte[] LoadEmbeddedFont(string resourceName)
    {
        var asm = typeof(RbtOsFontManagerImpl).Assembly;
        using var stream = asm.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded font resource '{resourceName}'.");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }
}

/// <summary>
/// <see cref="IFontCollection"/> exposing embedded Liberation Sans under <c>fonts:RbtOs</c>.
/// </summary>
public sealed class RbtOsEmbeddedFontCollection : IFontCollection
{
    public static readonly Uri CollectionKey = new("fonts:RbtOs");

    private static readonly FontFamily[] Families = { new(CollectionKey, RbtOsFontManagerImpl.DefaultFamily) };
    private IFontManagerImpl? _fontManager;

    public Uri Key => CollectionKey;
    public int Count => Families.Length;
    public FontFamily this[int index] => Families[index];

    public IEnumerator<FontFamily> GetEnumerator() => ((IEnumerable<FontFamily>)Families).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => Families.GetEnumerator();

    public void Initialize(IFontManagerImpl fontManager)
    {
        _fontManager = fontManager;
    }

    public bool TryGetGlyphTypeface(
        string familyName,
        FontStyle style,
        FontWeight weight,
        FontStretch stretch,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IGlyphTypeface? glyphTypeface)
    {
        if (_fontManager == null)
        {
            glyphTypeface = null;
            return false;
        }
        return _fontManager.TryCreateGlyphTypeface(familyName, style, weight, stretch, out glyphTypeface);
    }

    public bool TryMatchCharacter(
        int codepoint,
        FontStyle fontStyle,
        FontWeight fontWeight,
        FontStretch fontStretch,
        string? familyName,
        CultureInfo? culture,
        out Typeface typeface)
    {
        if (_fontManager == null)
        {
            typeface = default;
            return false;
        }
        return _fontManager.TryMatchCharacter(codepoint, fontStyle, fontWeight, fontStretch, culture, out typeface);
    }

    public void Dispose() { }
}
