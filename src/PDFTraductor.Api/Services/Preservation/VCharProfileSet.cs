using System.Collections.ObjectModel;

namespace PDFTraductor.Api.Services.Preservation;

public sealed class VCharProfileSet
{
    public VCharProfileSet(VCharProfile profile, IReadOnlyList<string> characterPatterns)
    {
        Profile = profile;
        CharacterPatterns = characterPatterns ?? throw new ArgumentNullException(nameof(characterPatterns));
    }

    public VCharProfile Profile { get; }

    public IReadOnlyList<string> CharacterPatterns { get; }

    public static VCharProfileSet Empty(VCharProfile profile) =>
        new(profile, new ReadOnlyCollection<string>(Array.Empty<string>()));
}
