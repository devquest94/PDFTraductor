namespace PDFTraductor.Api.Services.Preservation;

public interface IVCharProfileFactory
{
    VCharProfileSet Create(VCharProfile profile, IReadOnlyList<string>? basePatterns);
}
