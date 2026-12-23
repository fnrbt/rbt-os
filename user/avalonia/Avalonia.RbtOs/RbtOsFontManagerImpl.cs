using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Platform;

namespace Avalonia.RbtOs;

/// <summary>
/// Zero-Fontconfig font manager backed exclusively by embedded TrueType font resources
/// (<c>LiberationSans-Regular.ttf</c>, <c>LiberationSans-Bold.ttf</c>,
/// <c>LiberationMono-Regular.ttf</c>, and <c>LiberationMono-Bold.ttf</c>).
/// Delegates only stream-based platform typeface construction to Avalonia.Skia so Skia + HarfBuzz
/// shape and rasterize crisp proportional and monospace text without ever invoking libfontconfig
/// or scanning host directories.
/// </summary>
public sealed class RbtOsFontManagerImpl : IFontManagerImpl
{
    public const string DefaultFamily = "Liberation Sans";
    public const string DefaultMonoFamily = "Liberation Mono";

    private const string SansRegularResource = "Avalonia.RbtOs.Fonts.LiberationSans-Regular.ttf";
    private const string SansBoldResource = "Avalonia.RbtOs.Fonts.LiberationSans-Bold.ttf";
    private const string MonoRegularResource = "Avalonia.RbtOs.Fonts.LiberationMono-Regular.ttf";
    private const string MonoBoldResource = "Avalonia.RbtOs.Fonts.LiberationMono-Bold.ttf";

    private readonly IFontManagerImpl _skiaStreamBackend;
    private readonly IPlatformTypeface _sansRegular;
    private readonly IPlatformTypeface _sansBold;
    private readonly IPlatformTypeface _monoRegular;
    private readonly IPlatformTypeface _monoBold;
    private readonly GlyphTypeface _sansRegularGlyph;
    private readonly GlyphTypeface _sansBoldGlyph;
    private readonly GlyphTypeface _monoRegularGlyph;
    private readonly GlyphTypeface _monoBoldGlyph;
    private readonly string[] _installedFamilies = { DefaultFamily, DefaultMonoFamily };
    private readonly IReadOnlyList<Typeface> _sansFamilyTypefaces;
    private readonly IReadOnlyList<Typeface> _monoFamilyTypefaces;

    public RbtOsFontManagerImpl(IFontManagerImpl skiaStreamBackend)
    {
        _skiaStreamBackend = skiaStreamBackend ?? throw new ArgumentNullException(nameof(skiaStreamBackend));
        _sansRegular = LoadEmbeddedTypeface(SansRegularResource);
        _sansBold = LoadEmbeddedTypeface(SansBoldResource);
        _monoRegular = LoadEmbeddedTypeface(MonoRegularResource);
        _monoBold = LoadEmbeddedTypeface(MonoBoldResource);

        _sansRegularGlyph = new GlyphTypeface(_sansRegular, FontSimulations.None);
        _sansBoldGlyph = new GlyphTypeface(_sansBold, FontSimulations.None);
        _monoRegularGlyph = new GlyphTypeface(_monoRegular, FontSimulations.None);
        _monoBoldGlyph = new GlyphTypeface(_monoBold, FontSimulations.None);

        _sansFamilyTypefaces = new[]
        {
            new Typeface(DefaultFamily, FontStyle.Normal, FontWeight.Normal),
            new Typeface(DefaultFamily, FontStyle.Normal, FontWeight.Bold)
        };
        _monoFamilyTypefaces = new[]
        {
            new Typeface(DefaultMonoFamily, FontStyle.Normal, FontWeight.Normal),
            new Typeface(DefaultMonoFamily, FontStyle.Normal, FontWeight.Bold)
        };
    }

    public string GetDefaultFontFamilyName() => DefaultFamily;

    public string[] GetInstalledFontFamilyNames(bool checkForUpdates = false) => _installedFamilies;

    public static bool IsMonospaceFamily(string? familyName)
    {
        if (string.IsNullOrWhiteSpace(familyName))
            return false;

        foreach (var raw in familyName.Split(','))
        {
            var token = raw.Trim().Trim('\'', '"');
            if (token.Length == 0)
                continue;

            if (token.Equals("Liberation Mono", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("DejaVu Sans Mono", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("Cascadia Mono", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("Cascadia Code", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("Consolas", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("Courier New", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("Courier", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("Lucida Console", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("Menlo", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("Monaco", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("Ubuntu Mono", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("Source Code Pro", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("Fira Code", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("JetBrains Mono", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("Noto Sans Mono", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("monospace", StringComparison.OrdinalIgnoreCase) ||
                token.Contains("Mono", StringComparison.OrdinalIgnoreCase) ||
                token.Contains("Console", StringComparison.OrdinalIgnoreCase) ||
                token.Contains("Courier", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public bool TryCreateGlyphTypeface(
        string familyName,
        FontStyle style,
        FontWeight weight,
        FontStretch stretch,
        [NotNullWhen(true)] out IPlatformTypeface? platformTypeface)
    {
        // Always serve embedded Liberation Sans / Liberation Mono faces — zero Fontconfig lookup.
        var mono = IsMonospaceFamily(familyName);
        var bold = weight >= FontWeight.SemiBold;
        platformTypeface = mono
            ? (bold ? _monoBold : _monoRegular)
            : (bold ? _sansBold : _sansRegular);
        return true;
    }

    public bool TryCreateGlyphTypeface(
        Stream stream,
        FontSimulations fontSimulations,
        [NotNullWhen(true)] out IPlatformTypeface? platformTypeface)
    {
        // Stream-based path uses SKTypeface.FromStream directly (never touches Fontconfig).
        return _skiaStreamBackend.TryCreateGlyphTypeface(stream, fontSimulations, out platformTypeface);
    }

    public bool TryGetFamilyTypefaces(
        string familyName,
        [NotNullWhen(true)] out IReadOnlyList<Typeface>? familyTypefaces)
    {
        familyTypefaces = IsMonospaceFamily(familyName) ? _monoFamilyTypefaces : _sansFamilyTypefaces;
        return true;
    }

    public bool TryMatchCharacter(
        int codepoint,
        FontStyle fontStyle,
        FontWeight fontWeight,
        FontStretch fontStretch,
        string? familyName,
        CultureInfo? culture,
        [NotNullWhen(true)] out IPlatformTypeface? platformTypeface)
    {
        var mono = IsMonospaceFamily(familyName);
        var bold = fontWeight >= FontWeight.SemiBold;
        var primary = mono ? (bold ? _monoBoldGlyph : _monoRegularGlyph) : (bold ? _sansBoldGlyph : _sansRegularGlyph);
        var primaryPlatform = mono ? (bold ? _monoBold : _monoRegular) : (bold ? _sansBold : _sansRegular);
        if (primary.CharacterToGlyphMap.TryGetGlyph(codepoint, out _))
        {
            platformTypeface = primaryPlatform;
            return true;
        }

        var fallback = mono ? _monoRegularGlyph : _sansRegularGlyph;
        var fallbackPlatform = mono ? _monoRegular : _sansRegular;
        if (fallback.CharacterToGlyphMap.TryGetGlyph(codepoint, out _))
        {
            platformTypeface = fallbackPlatform;
            return true;
        }

        var other = mono ? _sansRegularGlyph : _monoRegularGlyph;
        var otherPlatform = mono ? _sansRegular : _monoRegular;
        if (other.CharacterToGlyphMap.TryGetGlyph(codepoint, out _))
        {
            platformTypeface = otherPlatform;
            return true;
        }

        platformTypeface = primaryPlatform;
        return false;
    }

    internal bool TryGetGlyphTypeface(
        string familyName,
        FontStyle style,
        FontWeight weight,
        FontStretch stretch,
        [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
    {
        var mono = IsMonospaceFamily(familyName);
        var bold = weight >= FontWeight.SemiBold;
        glyphTypeface = mono
            ? (bold ? _monoBoldGlyph : _monoRegularGlyph)
            : (bold ? _sansBoldGlyph : _sansRegularGlyph);
        return true;
    }

    private IPlatformTypeface LoadEmbeddedTypeface(string resourceName)
    {
        var bytes = LoadEmbeddedFont(resourceName);
        if (!_skiaStreamBackend.TryCreateGlyphTypeface(new MemoryStream(bytes, writable: false), FontSimulations.None, out var tf) || tf == null)
            throw new InvalidOperationException($"Failed to load embedded font '{resourceName}'.");
        return tf;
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
/// <see cref="IFontCollection"/> exposing embedded Liberation Sans and Liberation Mono under <c>fonts:RbtOs</c>.
/// </summary>
public sealed class RbtOsEmbeddedFontCollection : IFontCollection
{
    public static readonly Uri CollectionKey = new("fonts:RbtOs");

    private static readonly FontFamily[] Families =
    {
        new(CollectionKey, RbtOsFontManagerImpl.DefaultFamily),
        new(CollectionKey, RbtOsFontManagerImpl.DefaultMonoFamily)
    };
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
        [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
    {
        if (_fontManager is RbtOsFontManagerImpl rbt)
            return rbt.TryGetGlyphTypeface(familyName, style, weight, stretch, out glyphTypeface);

        if (_fontManager != null && _fontManager.TryCreateGlyphTypeface(familyName, style, weight, stretch, out var ptf))
        {
            glyphTypeface = new GlyphTypeface(ptf, FontSimulations.None);
            return true;
        }

        glyphTypeface = null;
        return false;
    }

    public bool TryGetFamilyTypefaces(
        string familyName,
        [NotNullWhen(true)] out IReadOnlyList<Typeface>? familyTypefaces)
    {
        if (_fontManager == null)
        {
            familyTypefaces = null;
            return false;
        }
        return _fontManager.TryGetFamilyTypefaces(familyName, out familyTypefaces);
    }

    public bool TryCreateSyntheticGlyphTypeface(
        GlyphTypeface glyphTypeface,
        FontStyle style,
        FontWeight weight,
        FontStretch stretch,
        [NotNullWhen(true)] out GlyphTypeface? syntheticGlyphTypeface)
    {
        syntheticGlyphTypeface = glyphTypeface;
        return true;
    }

    public bool TryGetNearestMatch(
        string familyName,
        FontStyle style,
        FontWeight weight,
        FontStretch stretch,
        [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
    {
        return TryGetGlyphTypeface(familyName, style, weight, stretch, out glyphTypeface);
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
        if (_fontManager.TryMatchCharacter(codepoint, fontStyle, fontWeight, fontStretch, familyName, culture, out var ptf))
        {
            typeface = new Typeface(ptf.FamilyName, fontStyle, ptf.Weight, fontStretch);
            return true;
        }
        typeface = new Typeface(RbtOsFontManagerImpl.IsMonospaceFamily(familyName)
            ? RbtOsFontManagerImpl.DefaultMonoFamily
            : RbtOsFontManagerImpl.DefaultFamily, fontStyle, fontWeight, fontStretch);
        return false;
    }

    public void Dispose() { }
}
