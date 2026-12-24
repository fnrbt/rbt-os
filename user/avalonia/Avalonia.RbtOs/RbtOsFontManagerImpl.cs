using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Platform;

namespace Avalonia.RbtOs;

/// <summary>
/// Zero-Fontconfig font manager backed by rbt-os <c>Fonts/1</c> + <c>Blob/1</c>
/// capabilities (chunked reads, zero embedded TTFs in <c>Avalonia.RbtOs.dll</c>).
/// Delegates only stream-based platform typeface construction to Avalonia.Skia so
/// Skia + HarfBuzz shape and rasterize real system fonts without ever invoking
/// libfontconfig or scanning host directories.
/// </summary>
public sealed class RbtOsFontManagerImpl : IFontManagerImpl
{
    public const string DefaultFamily = "Liberation Sans";
    public const string DefaultMonoFamily = "Liberation Mono";

    private sealed record LoadedFace(
        RbtOsFontFaceInfo Info,
        IPlatformTypeface PlatformTypeface,
        GlyphTypeface GlyphTypeface);

    private readonly IFontManagerImpl _skiaStreamBackend;
    private readonly List<LoadedFace> _faces = new();
    private readonly Dictionary<string, IReadOnlyList<Typeface>> _familyTypefaces = new(StringComparer.OrdinalIgnoreCase);
    private readonly string[] _installedFamilies;
    private readonly string _defaultFamilyName;

    public RbtOsFontManagerImpl(IFontManagerImpl skiaStreamBackend, IRbtOsFontProvider? fontProvider = null)
    {
        _skiaStreamBackend = skiaStreamBackend ?? throw new ArgumentNullException(nameof(skiaStreamBackend));
        var provider = fontProvider ?? new NativeRbtOsFontProvider();

        if (!provider.IsAvailable)
        {
            FontLoadError = provider.LastError ?? "Fonts/1 capability unavailable.";
            _installedFamilies = Array.Empty<string>();
            _defaultFamilyName = DefaultFamily;
            return;
        }

        try
        {
            var listed = provider.ListFaces();
            var errors = new List<string>();
            foreach (var info in listed)
            {
                using var blob = provider.OpenFace(info.Handle);
                if (blob == null)
                {
                    errors.Add($"open({info.Handle}:{info.Family}) returned null");
                    continue;
                }

                byte[] bytes;
                try
                {
                    bytes = RbtOsBlobReader.ReadAllChunked(blob);
                }
                catch (Exception ex) when (ex is InvalidOperationException or FormatException or ObjectDisposedException or ArgumentException)
                {
                    errors.Add($"read({info.Handle}:{info.Family}): {ex.Message}");
                    continue;
                }

                using var ms = new MemoryStream(bytes, writable: false);
                if (!_skiaStreamBackend.TryCreateGlyphTypeface(ms, FontSimulations.None, out var ptf) || ptf == null)
                {
                    errors.Add($"skia({info.Handle}:{info.Family}) failed to decode TTF");
                    continue;
                }

                var resolvedName = string.IsNullOrWhiteSpace(ptf.FamilyName) ? info.Family : ptf.FamilyName;
                var normalized = info with { Family = resolvedName };
                _faces.Add(new LoadedFace(normalized, ptf, new GlyphTypeface(ptf, FontSimulations.None)));
            }

            if (_faces.Count == 0)
            {
                FontLoadError = errors.Count > 0
                    ? "Fonts/1 returned no usable faces: " + string.Join("; ", errors)
                    : "Fonts/1 returned an empty font catalog.";
                _installedFamilies = Array.Empty<string>();
                _defaultFamilyName = DefaultFamily;
                return;
            }

            if (errors.Count > 0)
                FontLoadError = string.Join("; ", errors);

            var families = new List<string>();
            foreach (var grp in _faces.GroupBy(f => f.Info.Family, StringComparer.OrdinalIgnoreCase))
            {
                var canonical = grp.First().Info.Family;
                families.Add(canonical);
                _familyTypefaces[canonical] = grp
                    .Select(f => new Typeface(
                        canonical,
                        f.Info.Italic ? FontStyle.Italic : FontStyle.Normal,
                        (FontWeight)Math.Clamp(f.Info.Weight, 100, 900)))
                    .ToArray();
            }

            _installedFamilies = families.ToArray();

            var defaultFace = provider.DefaultFace();
            if (defaultFace.HasValue)
            {
                var matched = _faces.FirstOrDefault(f => f.Info.Handle == defaultFace.Value.Handle);
                _defaultFamilyName = matched?.Info.Family ?? _faces[0].Info.Family;
            }
            else if (_familyTypefaces.ContainsKey(DefaultFamily))
            {
                _defaultFamilyName = DefaultFamily;
            }
            else
            {
                _defaultFamilyName = _faces[0].Info.Family;
            }

            HasFontsCapability = true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or ObjectDisposedException or DllNotFoundException or EntryPointNotFoundException)
        {
            FontLoadError = $"Failed to load system fonts via Fonts/1 + Blob/1: {ex.Message}";
            _installedFamilies = Array.Empty<string>();
            _defaultFamilyName = DefaultFamily;
        }
    }

    public bool HasFontsCapability { get; }
    public string? FontLoadError { get; }
    public int LoadedFaceCount => _faces.Count;

    public string GetDefaultFontFamilyName() =>
        HasFontsCapability ? _defaultFamilyName : _skiaStreamBackend.GetDefaultFontFamilyName();

    public string[] GetInstalledFontFamilyNames(bool checkForUpdates = false) =>
        HasFontsCapability ? (string[])_installedFamilies.Clone() : _skiaStreamBackend.GetInstalledFontFamilyNames(checkForUpdates);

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
        if (!HasFontsCapability)
            return _skiaStreamBackend.TryCreateGlyphTypeface(familyName, style, weight, stretch, out platformTypeface);

        var best = FindBestFace(familyName, style, weight);
        platformTypeface = best.PlatformTypeface;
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
        if (!HasFontsCapability)
            return _skiaStreamBackend.TryGetFamilyTypefaces(familyName, out familyTypefaces);

        var best = FindBestFace(familyName, FontStyle.Normal, FontWeight.Normal);
        if (_familyTypefaces.TryGetValue(best.Info.Family, out familyTypefaces))
            return true;

        familyTypefaces = Array.Empty<Typeface>();
        return false;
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
        if (!HasFontsCapability)
        {
            return _skiaStreamBackend.TryMatchCharacter(
                codepoint, fontStyle, fontWeight, fontStretch, familyName, culture, out platformTypeface);
        }

        var primary = FindBestFace(familyName, fontStyle, fontWeight);
        if (primary.GlyphTypeface.CharacterToGlyphMap.TryGetGlyph(codepoint, out _))
        {
            platformTypeface = primary.PlatformTypeface;
            return true;
        }

        foreach (var candidate in _faces)
        {
            if (ReferenceEquals(candidate, primary))
                continue;
            if (candidate.GlyphTypeface.CharacterToGlyphMap.TryGetGlyph(codepoint, out _))
            {
                platformTypeface = candidate.PlatformTypeface;
                return true;
            }
        }

        platformTypeface = primary.PlatformTypeface;
        return false;
    }

    internal bool TryGetGlyphTypeface(
        string familyName,
        FontStyle style,
        FontWeight weight,
        FontStretch stretch,
        [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
    {
        if (!HasFontsCapability)
        {
            if (_skiaStreamBackend.TryCreateGlyphTypeface(familyName, style, weight, stretch, out var ptf))
            {
                glyphTypeface = new GlyphTypeface(ptf, FontSimulations.None);
                return true;
            }
            glyphTypeface = null;
            return false;
        }

        glyphTypeface = FindBestFace(familyName, style, weight).GlyphTypeface;
        return true;
    }

    private LoadedFace FindBestFace(string? familyName, FontStyle style, FontWeight weight)
    {
        var wantMono = IsMonospaceFamily(familyName);
        var wantItalic = style is FontStyle.Italic or FontStyle.Oblique;
        var targetWeight = (int)weight;

        var tokens = string.IsNullOrWhiteSpace(familyName)
            ? Array.Empty<string>()
            : familyName.Split(',')
                .Select(t => t.Trim().Trim('\'', '"'))
                .Where(t => t.Length > 0)
                .ToArray();

        LoadedFace? best = null;
        var bestScore = int.MinValue;

        foreach (var face in _faces)
        {
            var faceIsMono = IsMonospaceFamily(face.Info.Family);
            int tier;
            if (tokens.Any(t => string.Equals(t, face.Info.Family, StringComparison.OrdinalIgnoreCase)))
                tier = 3;
            else if (faceIsMono == wantMono)
                tier = 2;
            else
                tier = 1;

            var defaultBonus = string.Equals(face.Info.Family, _defaultFamilyName, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            var italicBonus = face.Info.Italic == wantItalic ? 1 : 0;
            var weightDist = Math.Abs(face.Info.Weight - targetWeight);
            var score = tier * 100_000 + defaultBonus * 10_000 + italicBonus * 2_000 + Math.Max(0, 1_999 - weightDist);

            if (score > bestScore)
            {
                bestScore = score;
                best = face;
            }
        }

        return best!;
    }
}

/// <summary>
/// <see cref="IFontCollection"/> exposing system fonts loaded via <c>Fonts/1</c> + <c>Blob/1</c>
/// under <c>fonts:RbtOs</c>.
/// </summary>
public sealed class RbtOsEmbeddedFontCollection : IFontCollection
{
    public static readonly Uri CollectionKey = new("fonts:RbtOs");

    private IFontManagerImpl? _fontManager;
    private FontFamily[] _families = Array.Empty<FontFamily>();

    public Uri Key => CollectionKey;
    public int Count => _families.Length;
    public FontFamily this[int index] => _families[index];

    public IEnumerator<FontFamily> GetEnumerator() => ((IEnumerable<FontFamily>)_families).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => _families.GetEnumerator();

    public void Initialize(IFontManagerImpl fontManager)
    {
        _fontManager = fontManager;
        _families = fontManager.GetInstalledFontFamilyNames()
            .Select(name => new FontFamily(CollectionKey, name))
            .ToArray();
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
