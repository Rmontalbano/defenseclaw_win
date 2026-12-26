using System.Globalization;
using System.IO;
using DefenseClaw.Core.Paths;

namespace DefenseClaw.App.Services;

/// <summary>
/// Which copy of the DefenseClaw CLI is behind the launcher. <c>defenseclaw.exe</c> only starts a Python environment, and a repair or a reinstall of the
/// same version changes that environment while the launcher keeps its size and write time, so the launcher's stamps alone would let
/// <see cref="RuntimeProbeDiskCache"/> serve answers that belong to an environment that is gone.
/// </summary>
internal static class RuntimeInstallStamp
{
    /// <summary>
    /// A text that changes when the installed Python environment does: the interpreter, the environment's own files, the package's install record and
    /// the package folder (a package added or removed moves its write time). Both layouts are stamped when both are there. Null when there is no
    /// environment, one that cannot be read or is not the shape an installer leaves, or an editable install, whose code changes without any of these
    /// moving: the caller then keeps nothing between launches.
    /// </summary>
    public static string? For(DefenseClawPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);

        try
        {
            var parts = new List<string>();
            foreach (var (root, python) in new[]
            {
                (Path.GetDirectoryName(paths.SetupPythonPath), paths.SetupPythonPath),
                (Path.GetDirectoryName(Path.GetDirectoryName(paths.VenvPythonPath)), paths.VenvPythonPath),
            })
            {
                if (root is null || !Directory.Exists(root))
                {
                    continue;
                }

                var packages = Path.Combine(root, "Lib", "site-packages");
                var records = Directory.GetDirectories(packages, "defenseclaw-*.dist-info");
                if (records.Length != 1 || IsEditable(records[0]) ||
                    Stamp(python) is not { } interpreter || Stamp(Path.Combine(records[0], "RECORD")) is not { } record)
                {
                    return null;
                }

                parts.AddRange(
                [
                    interpreter,
                    record,
                    Stamp(Path.Combine(root, "pyvenv.cfg")) ?? "-",
                    Stamp(Path.Combine(root, "Scripts", "defenseclaw.exe")) ?? "-",
                    Ticks(Directory.GetLastWriteTimeUtc(packages)),
                ]);
            }

            return parts.Count == 0 ? null : string.Join('|', parts);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    private static string? Stamp(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? $"{info.FullName}*{info.Length.ToString(CultureInfo.InvariantCulture)}*{Ticks(info.LastWriteTimeUtc)}" : null;
    }

    private static string Ticks(DateTime utc) => utc.Ticks.ToString(CultureInfo.InvariantCulture);

    private static bool IsEditable(string distInfo)
    {
        var origin = Path.Combine(distInfo, "direct_url.json");
        return File.Exists(origin) && File.ReadAllText(origin).Contains("\"editable\"", StringComparison.Ordinal);
    }
}
