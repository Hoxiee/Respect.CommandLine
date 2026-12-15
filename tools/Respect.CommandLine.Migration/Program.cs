using Respect.CommandLine.Migration;

return await MigrationCli.BuildApplication().RunAsync(args).ConfigureAwait(false);
