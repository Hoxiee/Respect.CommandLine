using Respect.CommandLine;

// A minimal host: add commands and options here, then use `acme --help`, `acme greet --name Ada`,
// and `acme mcp serve` (or `acme mcp describe`) to inspect the same catalog from a terminal or an
// AI agent. Replace "Acme"/"acme" with your own application and command ids.
var application = StaticCommandLineApplication.Create(
        "acme",
        "1.0.0",
        "A command-line application built with Respect.CommandLine.")
    .Command(
        "acme.greet",
        command => command
            .Summary("Greet someone.")
            .Option("name", option => option
                .Takes(ValueTypeRef.String)
                .Required()
                .Summary("Who to greet."))
            .OutputSchema("""{"type":"object","properties":{"message":{"type":"string"}},"required":["message"]}"""),
        context =>
        {
            var name = context.Values.GetValue<string>("name");
            var message = $"Hello, {name}!";

            context.Output.WriteLine(message);
            context.Output.AddData("message", message);
            return 0;
        })
    .AddMcp()
    .Build();

return await application.RunAsync(args).ConfigureAwait(false);
