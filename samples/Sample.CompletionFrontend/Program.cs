using Respect.CommandLine;

// The script passes --snapshot only when `--cache` was configured; otherwise the path comes
// from the same environment variable the host wrote with.
var (path, application, line) = args switch
{
    ["--snapshot", var snapshot, "--app", var app, "--", var text] => (snapshot, app, text),
    ["--app", var app, "--", var text] =>
        (Environment.GetEnvironmentVariable("RESPECT_SAMPLE_COMPLETION_CACHE"), app, text),
    _ => (null, null, null),
};

if (path is null || application is null || line is null
    || !CompletionSnapshot.TryComplete(path, application, line, out var response))
{
    return ExitCodes.Failure;
}

Console.Write(response);
return ExitCodes.Success;
