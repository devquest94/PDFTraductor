namespace PDFTraductor.Api.Services;

public interface IPathGuard
{
    string Root { get; }
    string ResolveUnderRoot(string relativeOrAbsolute);
    string Combine(params string[] parts);
    bool IsUnderRoot(string fullPath);
}

public interface IJobsPathGuard : IPathGuard { }
public interface IInputPathGuard : IPathGuard { }
public interface IOutputPathGuard : IPathGuard { }

public class PathGuard
{
    public string EnsureUnderRoot(string root, string fullPath)
    {
        var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;

        if (!fullPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException($"Path '{fullPath}' is outside of the allowed root '{root}'.");
        }

        return fullPath;
    }

    public string ResolveUnderRoot(string root, string relativeOrAbsolute)
    {
        if (string.IsNullOrWhiteSpace(relativeOrAbsolute))
        {
            throw new ArgumentException("Path cannot be empty.", nameof(relativeOrAbsolute));
        }

        var combined = Path.IsPathRooted(relativeOrAbsolute)
            ? relativeOrAbsolute
            : Path.Combine(root, relativeOrAbsolute);

        return EnsureUnderRoot(root, Path.GetFullPath(combined));
    }

    public string Combine(string root, string[] parts)
    {
        if (parts is null || parts.Length == 0)
        {
            throw new ArgumentException("At least one path part is required.", nameof(parts));
        }

        var combined = parts.Aggregate(root, Path.Combine);
        return EnsureUnderRoot(root, Path.GetFullPath(combined));
    }

    public bool IsUnderRoot(string root, string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return false;
        }

        try
        {
            EnsureUnderRoot(root, Path.GetFullPath(fullPath));
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}

public sealed class JobsPathGuard : PathGuard, IJobsPathGuard
{
    public JobsPathGuard(string root) { Root = Path.GetFullPath(root); }
    public string Root { get; }
    public string ResolveUnderRoot(string p) => base.ResolveUnderRoot(Root, p);
    public string Combine(params string[] parts) => base.Combine(Root, parts);
    public bool IsUnderRoot(string fullPath) => base.IsUnderRoot(Root, fullPath);
}

internal sealed class InputPathGuard : PathGuard, IInputPathGuard
{
    public InputPathGuard(string root) { Root = Path.GetFullPath(root); }
    public string Root { get; }
    public string ResolveUnderRoot(string p) => base.ResolveUnderRoot(Root, p);
    public string Combine(params string[] parts) => base.Combine(Root, parts);
    public bool IsUnderRoot(string fullPath) => base.IsUnderRoot(Root, fullPath);
}

internal sealed class OutputPathGuard : PathGuard, IOutputPathGuard
{
    public OutputPathGuard(string root) { Root = Path.GetFullPath(root); }
    public string Root { get; }
    public string ResolveUnderRoot(string p) => base.ResolveUnderRoot(Root, p);
    public string Combine(params string[] parts) => base.Combine(Root, parts);
    public bool IsUnderRoot(string fullPath) => base.IsUnderRoot(Root, fullPath);
}
