namespace PDFTraductor.Api.Performance;

public enum TranslationPhase
{
    ResolveExecutable,
    ResolvePrompt,
    BuildArguments,
    PrepareInput,
    SlicePdf,
    StartProcess,
    Pdf2ZhProcessing,
    OutputDetection,
    OutputMove,
    Cleanup,
    Total
}
