using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Services;

namespace PDFTraductor.Tests;

public class CommandLineDumpTests
{
    [Fact]
    public void Dump_RealPdf2ZhCommandLine_WithAndWithoutPreservation()
    {
        var sut = new PdfArgumentBuilder();

        var realistic = new TranslationRequestFields
        {
            InputPath = "C:\\Codigo\\PDFTraductor\\data\\jobs\\aaaaaaaa\\in.pdf",
            OutputDirectory = "C:\\Codigo\\PDFTraductor\\data\\jobs\\aaaaaaaa\\out",
            SourceLanguage = "en",
            TargetLanguage = "es",
            Pages = "232-234",
            Threads = 4,
            Service = "openailiked",
            PromptPath = "tools\\prompts\\translation-prompt.txt"
        };

        var withTcp = new TranslationRequestFields
        {
            InputPath = realistic.InputPath,
            OutputDirectory = realistic.OutputDirectory,
            SourceLanguage = realistic.SourceLanguage,
            TargetLanguage = realistic.TargetLanguage,
            Pages = realistic.Pages,
            Threads = realistic.Threads,
            Service = realistic.Service,
            PromptPath = realistic.PromptPath,
            Preservation = new TechnicalContentPreservationOptions()
        };

        var withoutTcp = new TranslationRequestFields
        {
            InputPath = realistic.InputPath,
            OutputDirectory = realistic.OutputDirectory,
            SourceLanguage = realistic.SourceLanguage,
            TargetLanguage = realistic.TargetLanguage,
            Pages = realistic.Pages,
            Threads = realistic.Threads,
            Service = realistic.Service,
            PromptPath = realistic.PromptPath,
            Preservation = new TechnicalContentPreservationOptions { Enabled = false }
        };

        var argsWithTcp = sut.BuildArguments(withTcp);
        var argsWithoutTcp = sut.BuildArguments(withoutTcp);

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("=== WITHOUT TechnicalContentPreservation ===");
        sb.AppendLine(sut.ComposeCommandLine(argsWithoutTcp));
        sb.AppendLine();
        sb.AppendLine("=== WITH TechnicalContentPreservation.Enabled=true (defaults) ===");
        sb.AppendLine(sut.ComposeCommandLine(argsWithTcp));
        sb.AppendLine();
        sb.AppendLine($"Argument count: {argsWithTcp.Count}");

        var path = Path.Combine(Path.GetTempPath(), "pdftrad-cmdline.txt");
        File.WriteAllText(path, sb.ToString());
        _dumpPath = path;
    }

    public static string DumpPath => _dumpPath;
    private static string _dumpPath = string.Empty;
}
