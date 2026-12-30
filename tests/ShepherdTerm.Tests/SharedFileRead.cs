namespace ShepherdTerm.Tests;

/// <summary>
/// Reads a file another thread may be appending to (logs written by background work under test).
/// <c>File.ReadAllText</c> asks for exclusive-write sharing and fails with "file in use" while the
/// writer has it open; this allows concurrent writers and retries briefly.
/// </summary>
internal static class SharedFileRead
{
    public static string ReadAllText(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (!File.Exists(path))
                    return "";
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(25);
            }
        }
    }
}
