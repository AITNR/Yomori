using System;
using System.IO;

namespace Yomori.Services;

internal static class ArtifactFileWriter
{
    internal static bool Publish(string path, Action<Stream> write, string operation, string format, string? correlation,
        Action<string, Exception>? reportFailure = null)
    {
        string? temporary = null;
        var stage = "open-temporary";
        try
        {
            var candidate = Path.Combine(Path.GetDirectoryName(path)!, $".{format}-{Guid.NewGuid():N}.tmp");
            using (var stream = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temporary = candidate;
                stage = "write-" + format;
                write(stream);
                stage = "close-" + format;
            }
            stage = "publish-" + format;
            File.Move(temporary, path, overwrite: true);
            temporary = null;
            return true;
        }
        catch (Exception error)
        {
            var failureStage = $"{operation}.{stage}";
            if (reportFailure is null) FailureLog.Write(failureStage, error, correlation);
            else reportFailure(failureStage, error);
            return false;
        }
        finally
        {
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (Exception error) { FailureLog.Write($"{operation}.cleanup-temporary", error, correlation); }
            }
        }
    }
}
