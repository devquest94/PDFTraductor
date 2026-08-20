using PDFTraductor.Api.Models;

namespace PDFTraductor.Api.Services;

public interface IMiniMaxModelVerifier
{
    Task<MiniMaxVerification> VerifyAsync(CancellationToken cancellationToken);
    MiniMaxVerification GetCachedIfFresh();
}
