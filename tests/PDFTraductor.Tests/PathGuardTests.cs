using PDFTraductor.Api.Services;

namespace PDFTraductor.Tests;

public class PathGuardTests
{
    [Fact]
    public void AcceptsPathsUnderRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "pdftrad_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sut = new JobsPathGuard(root);
            var resolved = sut.Combine("child", "file.pdf");
            Assert.StartsWith(root, resolved);
            Assert.True(sut.IsUnderRoot(resolved));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void RejectsPathsOutsideRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "pdftrad_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sut = new JobsPathGuard(root);
            Assert.Throws<UnauthorizedAccessException>(() => sut.Combine("..", "Windows", "System32"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void RejectsEmptyPath()
    {
        var root = Path.Combine(Path.GetTempPath(), "pdftrad_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sut = new JobsPathGuard(root);
            Assert.Throws<ArgumentException>(() => sut.ResolveUnderRoot(""));
            Assert.Throws<ArgumentException>(() => sut.Combine());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
