using System.Collections.ObjectModel;

namespace PDFTraductor.Api.Services.Preservation;

public sealed class VCharProfileFactory : IVCharProfileFactory
{
    public const string CurrentUnicodeBlockPattern = @"[\u0080-\ufaff]";

    public const string ApostropheFriendlyUnicodeBlockPattern = @"[\u0080-\u2017\u201c-\ufaff]";

    public static readonly IReadOnlyList<char> ApostropheFriendlyExcludedCharacters =
        new ReadOnlyCollection<char>(new[] { '\u2018', '\u2019', '\u201a', '\u201b' });

    public VCharProfileSet Create(VCharProfile profile, IReadOnlyList<string>? basePatterns)
    {
        if (basePatterns is null || basePatterns.Count == 0)
        {
            return VCharProfileSet.Empty(profile);
        }

        if (profile == VCharProfile.Current)
        {
            return new VCharProfileSet(profile, new ReadOnlyCollection<string>(basePatterns.ToList()));
        }

        var mapped = basePatterns.Select(ToApostropheFriendly).ToList();
        return new VCharProfileSet(profile, new ReadOnlyCollection<string>(mapped));
    }

    public static string ToApostropheFriendly(string pattern) =>
        string.Equals(pattern, CurrentUnicodeBlockPattern, StringComparison.Ordinal)
            ? ApostropheFriendlyUnicodeBlockPattern
            : pattern;
}
