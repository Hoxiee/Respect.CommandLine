using System.Text;

namespace Respect.CommandLine.Migration;

internal static class MigrationOutputWriter
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    internal static bool TryWrite(
        string path,
        string content,
        bool overwrite,
        out string errorCode,
        out string error)
    {
        errorCode = DiagnosticCodes.InvalidValue;
        error = string.Empty;

        string fullPath;

        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception exception) when (exception is ArgumentException
            or NotSupportedException
            or PathTooLongException)
        {
            error = $"Invalid output path '{path}': {exception.Message}";
            return false;
        }

        if (Directory.Exists(fullPath))
        {
            errorCode = DiagnosticCodes.InvalidValue;
            error = $"Output path '{path}' is a directory.";
            return false;
        }

        var exists = File.Exists(fullPath);

        if (exists)
        {
            try
            {
                var attributes = File.GetAttributes(fullPath);

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    errorCode = DiagnosticCodes.InvalidValue;
                    error = $"Refusing to write through symbolic link or reparse point '{path}'.";
                    return false;
                }

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    errorCode = DiagnosticCodes.InvalidValue;
                    error = $"Output path '{path}' is a directory.";
                    return false;
                }
            }
            catch (Exception exception) when (exception is IOException
                or UnauthorizedAccessException
                or NotSupportedException)
            {
                errorCode = DiagnosticCodes.HandlerFailed;
                error = $"Cannot inspect output path '{path}': {exception.Message}";
                return false;
            }

            if (!overwrite)
            {
                error = $"Output file '{path}' already exists; use --force to overwrite.";
                return false;
            }

            return TryWriteAtomically(fullPath, content, out errorCode, out error);
        }

        try
        {
            using var stream = new FileStream(
                fullPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096);
            using var writer = new StreamWriter(stream, Utf8NoBom);
            writer.Write(content);
            return true;
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException)
        {
            errorCode = DiagnosticCodes.HandlerFailed;
            error = $"Cannot write output path '{path}': {exception.Message}";
            return false;
        }
    }

    private static bool TryWriteAtomically(
        string fullPath,
        string content,
        out string errorCode,
        out string error)
    {
        errorCode = DiagnosticCodes.HandlerFailed;
        error = string.Empty;
        var directory = Path.GetDirectoryName(fullPath);

        if (string.IsNullOrEmpty(directory))
        {
            directory = Directory.GetCurrentDirectory();
        }

        if (!Directory.Exists(directory))
        {
            errorCode = DiagnosticCodes.InvalidValue;
            error = $"Output directory '{directory}' does not exist.";
            return false;
        }

        var temporaryPath = Path.Combine(
            directory,
            "." + Path.GetFileName(fullPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");

        try
        {
            using (var stream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096))
            using (var writer = new StreamWriter(stream, Utf8NoBom))
            {
                writer.Write(content);
            }

            File.Move(temporaryPath, fullPath, overwrite: true);
            return true;
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException)
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            errorCode = DiagnosticCodes.HandlerFailed;
            error = $"Cannot overwrite output path '{fullPath}': {exception.Message}";
            return false;
        }
    }
}
