using System.IO;

namespace ManeuverStudio;

internal static class AtomicTextFile
{
    public static void Write(string path, string contents, bool overwrite = true)
    {
        var target = Path.GetFullPath(path);
        var staging = Path.Combine(Path.GetDirectoryName(target)!, $".maneuver-{Guid.NewGuid():N}.tmp");
        bool created = false;
        try
        {
            using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                using var writer = new StreamWriter(stream);
                writer.Write(contents);
            }
            File.Move(staging, target, overwrite);
        }
        catch (Exception error) when (created && error is (IOException or UnauthorizedAccessException))
        {
            try { File.Delete(staging); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"{error.Message} Could not remove temporary file '{staging}': {cleanup.Message}",
                    new AggregateException(error, cleanup));
            }
            throw;
        }
    }
}
