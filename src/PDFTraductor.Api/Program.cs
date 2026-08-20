using Microsoft.AspNetCore.Http.Features;
using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Endpoints;
using PDFTraductor.Api.Logging;
using PDFTraductor.Api.Services;
using PDFTraductor.Api.Services.Chunking;
using PDFTraductor.Api.Services.Concurrency;
using PDFTraductor.Api.Services.PdfMerging;
using PDFTraductor.Api.Services.Preflight;
using PDFTraductor.Api.Workers;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<PdfTranslationOptions>(builder.Configuration.GetSection(PdfTranslationOptions.SectionName));
builder.Services.Configure<MiniMaxOptions>(builder.Configuration.GetSection(MiniMaxOptions.SectionName));
builder.Services.Configure<TechnicalContentPreservationOptions>(builder.Configuration.GetSection(TechnicalContentPreservationOptions.SectionName));
builder.Services.Configure<PDFTraductor.Api.Configuration.PerformanceOptions>(builder.Configuration.GetSection(PerformanceOptions.SectionName));

var contentRoot = builder.Environment.ContentRootPath;

var pdfOptions = builder.Configuration.GetSection(PdfTranslationOptions.SectionName).Get<PdfTranslationOptions>() ?? new PdfTranslationOptions();
var inputDirAbs = Path.IsPathRooted(pdfOptions.InputDirectory)
    ? pdfOptions.InputDirectory
    : Path.Combine(contentRoot, pdfOptions.InputDirectory);
var jobsDirAbs = Path.IsPathRooted(pdfOptions.JobsDirectory)
    ? pdfOptions.JobsDirectory
    : Path.Combine(contentRoot, pdfOptions.JobsDirectory);

Directory.CreateDirectory(inputDirAbs);
Directory.CreateDirectory(jobsDirAbs);

builder.Services.AddSingleton<IInputPathGuard>(_ => new InputPathGuard(inputDirAbs));
builder.Services.AddSingleton<IJobsPathGuard>(_ => new JobsPathGuard(jobsDirAbs));

builder.Services.AddSingleton<IFileNameSanitizer, FileNameSanitizer>();

builder.Services.AddSingleton<IPdfValidator>(sp =>
{
    var opts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<PdfTranslationOptions>>().Value;
    var max = (long)opts.MaxPdfSizeMB * 1024L * 1024L;
    return new PdfValidator(max);
});

builder.Services.AddSingleton<PDFTraductor.Api.Services.Preservation.IVCharProfileFactory,
    PDFTraductor.Api.Services.Preservation.VCharProfileFactory>();
builder.Services.AddSingleton<IPdfArgumentBuilder, PdfArgumentBuilder>();
builder.Services.AddSingleton<IPdf2ZhExecutableResolver, Pdf2ZhExecutableResolver>();
builder.Services.AddSingleton<IPromptPathResolver, PromptPathResolver>();
builder.Services.AddSingleton<IPromptComposer, PromptComposer>();
builder.Services.AddSingleton<PDFTraductor.Api.Services.PhysicalPageSlicing.IPdfPageExtractor,
    PDFTraductor.Api.Services.PhysicalPageSlicing.PdfSharpPageExtractor>();
builder.Services.AddSingleton<PDFTraductor.Api.Services.PhysicalPageSlicing.PhysicalPageSlicingService>();
builder.Services.AddSingleton<PDFTraductor.Api.Services.ITranslationPerformanceRecorderFactory,
    PDFTraductor.Api.Services.TranslationPerformanceRecorderFactory>();
builder.Services.AddSingleton<PDFTraductor.Api.Services.Subprocess.ISubprocessStartInfoFactory,
    PDFTraductor.Api.Services.Subprocess.SubprocessStartInfoFactory>();
builder.Services.AddSingleton<IJobStore, FileJobStore>();
builder.Services.AddSingleton<ITranslationChunkStore, FileTranslationChunkStore>();
builder.Services.AddSingleton<IPdfMerger, PdfSharpPdfMerger>();
builder.Services.AddSingleton<IProviderLoadEventRecorder, ProviderLoadEventRecorder>();
builder.Services.AddSingleton<IPdfPreflightValidator, PdfPreflightValidator>();

builder.Services.AddSingleton<ITranslationResourceGovernor>(sp =>
{
    var capacity = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<PdfTranslationOptions>>().Value.MaxConcurrentPdf2ZhProcesses;
    return new TranslationResourceGovernor(capacity);
});

builder.Services.AddSingleton<IChunkRetryDelay>(sp =>
{
    var seconds = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<PdfTranslationOptions>>().Value.Chunking.RetryBaseDelaySeconds;
    return new ExponentialJitterChunkRetryDelay(TimeSpan.FromSeconds(seconds));
});

builder.Services.AddSingleton<ISinglePdfTranslationEngine, PdfMathTranslateEngine>();

builder.Services.AddSingleton<PDFTraductor.Api.Services.Chunking.IChunkWorkerPool,
    PDFTraductor.Api.Services.Chunking.ChunkWorkerPool>();
builder.Services.AddSingleton<PDFTraductor.Api.Services.Chunking.IAssemblySegmentPlanner,
    PDFTraductor.Api.Services.Chunking.AssemblySegmentPlanner>();

builder.Services.AddSingleton<ChunkedPdfTranslationEngine>(sp =>
    new ChunkedPdfTranslationEngine(
        sp.GetRequiredService<ISinglePdfTranslationEngine>(),
        sp.GetRequiredService<ITranslationChunkStore>(),
        sp.GetRequiredService<IJobStore>(),
        sp.GetRequiredService<PDFTraductor.Api.Services.PhysicalPageSlicing.IPdfPageExtractor>(),
        sp.GetRequiredService<IPdfMerger>(),
        sp.GetRequiredService<ITranslationResourceGovernor>(),
        sp.GetRequiredService<IChunkRetryDelay>(),
        sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<PdfTranslationOptions>>(),
        sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<MiniMaxOptions>>(),
        sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<TechnicalContentPreservationOptions>>(),
        sp.GetRequiredService<IPromptPathResolver>(),
        sp.GetRequiredService<IPromptComposer>(),
        sp.GetRequiredService<ISensitiveValueProvider>(),
        sp.GetRequiredService<IJobsPathGuard>(),
        sp.GetRequiredService<IHostEnvironment>(),
        sp.GetRequiredService<ILogger<ChunkedPdfTranslationEngine>>(),
        sp.GetRequiredService<PDFTraductor.Api.Services.Chunking.IChunkWorkerPool>(),
        assemblySegmentPlanner: null,
        loadCoordinator: null,
        timeProvider: null,
        loadEventRecorder: sp.GetRequiredService<IProviderLoadEventRecorder>(),
        preflight: sp.GetRequiredService<IPdfPreflightValidator>()));
builder.Services.AddSingleton<IPdfTranslationEngine>(sp => sp.GetRequiredService<ChunkedPdfTranslationEngine>());

builder.Services.AddSingleton<ITranslationQueue>(sp =>
    new ChannelTranslationQueue(
        sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<PdfTranslationOptions>>().Value.QueueCapacity,
        sp.GetRequiredService<ILogger<ChannelTranslationQueue>>()));

builder.Services.AddSingleton<ISensitiveValueProvider, EnvironmentSensitiveValueProvider>();
builder.Services.AddSingleton<IMiniMaxModelVerifier, MiniMaxModelVerifier>();
builder.Services.AddHttpClient<IMiniMaxModelVerifier, MiniMaxModelVerifier>();

if (!builder.Environment.IsEnvironment("Testing"))
{
    builder.Services.AddHostedService<TranslationBackgroundService>();
}

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o =>
{
    o.SwaggerDoc("v1", new Microsoft.OpenApi.OpenApiInfo
    {
        Title = "PDFTraductor",
        Version = "v1",
        Description = "Minimal .NET 10 API that orchestrates PDFMathTranslate with the MiniMax Subscription Key to translate PDFs preserving layout."
    });
    o.OperationFilter<PDFTraductor.Api.Swagger.TranslationOpenApiFilter>();
});

var maxPdfBytes = (long)pdfOptions.MaxPdfSizeMB * 1024L * 1024L;
builder.WebHost.ConfigureKestrel((_, opts) =>
{
    opts.Limits.MaxRequestBodySize = maxPdfBytes;
});

builder.Services.Configure<FormOptions>(o =>
{
    o.MultipartBodyLengthLimit = maxPdfBytes;
    o.ValueLengthLimit = int.MaxValue;
    o.MultipartHeadersLengthLimit = int.MaxValue;
});

var app = builder.Build();

app.UseSwagger();
app.UseSwaggerUI(o =>
{
    o.SwaggerEndpoint("/swagger/v1/swagger.json", "PDFTraductor v1");
    o.RoutePrefix = "swagger";
});

app.MapHealthEndpoints();
app.MapTranslationEndpoints();

app.MapGet("/", () => Results.Redirect("/swagger"))
    .WithName("Root")
    .WithSummary("Redirect to Swagger UI.")
    .ExcludeFromDescription();

app.Run();

public partial class Program;
