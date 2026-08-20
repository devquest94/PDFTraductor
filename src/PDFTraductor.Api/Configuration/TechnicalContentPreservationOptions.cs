using PDFTraductor.Api.Services.Preservation;

namespace PDFTraductor.Api.Configuration;

public sealed class TechnicalContentPreservationOptions
{
    public const string SectionName = "TechnicalContentPreservation";

    public bool Enabled { get; set; } = true;

    public bool PreserveTechnicalContent { get; set; } = true;

    public bool PreserveFormulas { get; set; } = true;

    public List<string> PreservedTechnicalFontPatterns { get; set; } = DefaultTechnicalFontPatterns();

    public List<string> PreservedFormulaFontPatterns { get; set; } = DefaultFormulaFontPatterns();

    public List<string> PreservedCharacterPatterns { get; set; } = DefaultCharacterPatterns();

    public VCharProfile VCharProfile { get; set; } = VCharProfile.Current;

    public string PromptPath { get; set; } = "tools/prompts/translation-prompt.txt";

    public static List<string> DefaultTechnicalFontPatterns() => new()
    {
        // Common monospace families used by technical books. Each
        // pattern is applied verbatim as a regex on the font name.
        ".*Consolas.*",
        ".*Courier.*",
        ".*Cascadia.*",
        ".*Mono.*",
        ".*FiraCode.*",
        ".*JetBrainsMono.*",
        ".*SourceCode.*",
        ".*Monaco.*",
        ".*RobotoMono.*",
        ".*DejaVuSansMono.*",
        ".*UbuntuMono.*",
        ".*LiberationMono.*"
    };

    public static List<string> DefaultFormulaFontPatterns() => new()
    {
        // Latex / formula / math font families recommended by pdf2zh upstream.
        // These are only applied when PreserveFormulas == true.
        "CM[^R]",
        "CM.M",
        "XY",
        "MT",
        "BL",
        "RM",
        "EU",
        "LA",
        "RS",
        "LINE",
        "LCIRCLE",
        "TeX-",
        "rsfs",
        "txsy",
        "wasy",
        "stmary",
        ".*Sym.*",
        ".*Math.*"
    };

    public static List<string> DefaultCharacterPatterns() => new()
    {
        @"\(",
        @"\|",
        @"\)",
        @"\+",
        @"=",
        @"\d",
        @"[\u0080-\ufaff]"
    };
}
