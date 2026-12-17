using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Tests;

public sealed class RedactionTests
{
    [Fact]
    public void OverlappingMatchesBecomeOneMarker()
    {
        var overlapping = new SecretRedactor(["ab", "bc"]);
        Assert.Equal("[REDACTED]", overlapping.Redact("abc"));

        var nested = new SecretRedactor(["abc", "abcdef"]);
        Assert.Equal("[REDACTED][REDACTED]", nested.Redact("abcabcdef"));
    }

    [Fact]
    public void ReplacementTextIsNotScannedAgain()
    {
        var redactor = new SecretRedactor(["A", "REDACTED"]);
        var output = redactor.Redact("A");

        Assert.NotEqual("A", output);
        Assert.DoesNotContain("REDACTED", output, StringComparison.Ordinal);
    }

    [Fact]
    public void MarkerNeverContainsASecret()
    {
        var redactor = new SecretRedactor(["REDACTED"]);
        var output = redactor.Redact("my REDACTED value");

        Assert.DoesNotContain("REDACTED", output, StringComparison.Ordinal);
        Assert.DoesNotContain(Redaction.Marker, redactor.Marker, StringComparison.Ordinal);
    }

    [Fact]
    public void StreamingMatchesWholeStringAtEverySplit()
    {
        var redactor = new SecretRedactor(["abc", "abcab", "bc"]);
        const string text = "abc!abcab";
        var whole = redactor.Redact(text);

        for (var split = 0; split <= text.Length; split++)
        {
            var session = redactor.CreateSession();
            var streamed = session.Write(text[..split]) + session.Write(text[split..]) + session.Flush();

            Assert.Equal(whole, streamed);
            Assert.Equal(string.Empty, session.Flush());
        }

        var single = redactor.CreateSession();
        var builder = new System.Text.StringBuilder();

        foreach (var character in text)
        {
            builder.Append(single.Write(character.ToString()));
        }

        builder.Append(single.Flush());
        Assert.Equal(whole, builder.ToString());
    }

    [Fact]
    public void StreamingHandlesSecretInsideLookahead()
    {
        var redactor = new SecretRedactor(["abcd"]);
        var session = redactor.CreateSession();

        var output = session.Write("xab") + session.Write("cdy") + session.Flush();

        Assert.Equal("x[REDACTED]y", output);
    }

    [Fact]
    public void JsonRedactionCopiesPreservesTypesAndRedactsKeys()
    {
        var redactor = new SecretRedactor(["token"]);
        var node = new JsonObject
        {
            ["token"] = JsonValue.Create("token-value"),
            ["number"] = JsonValue.Create(7),
            ["flag"] = JsonValue.Create(true),
            ["nothing"] = null,
            ["nested"] = new JsonArray { JsonValue.Create("a token"), JsonValue.Create(2) },
        };

        var redacted = redactor.Redact(node)!.AsObject();

        Assert.Equal("[REDACTED]-value", (string?)redacted["[REDACTED]"]);
        Assert.Null(redacted["token"]);
        Assert.Equal(7, (int?)redacted["number"]);
        Assert.True((bool?)redacted["flag"]);
        Assert.Null(redacted["nothing"]);
        Assert.Equal("a [REDACTED]", (string?)redacted["nested"]![0]);
        Assert.Equal(2, (int?)redacted["nested"]![1]);
        Assert.Equal("token-value", (string?)node["token"]);
    }

    [Fact]
    public void RedactionMarkerCannotRecreateASecretAcrossItsBoundaries()
    {
        var redactor = new SecretRedactor(["a[REDACTED]b", "X"]);
        var output = redactor.Redact("aXb");
        Assert.DoesNotContain("a[REDACTED]b", output, StringComparison.Ordinal);
        Assert.DoesNotContain("X", output, StringComparison.Ordinal);

        var session = redactor.CreateSession();
        var streamed = session.Write("a") + session.Write("X") + session.Write("b") + session.Flush();
        Assert.Equal(output, streamed);
        Assert.DoesNotContain("a[REDACTED]b", streamed, StringComparison.Ordinal);
        Assert.DoesNotContain("X", streamed, StringComparison.Ordinal);
    }

    [Fact]
    public void MarkerSelectionSurvivesPathologicalThreeCharacterCandidates()
    {
        var secrets = new List<string> { "[REDACTED]" };
        var block = new System.Text.StringBuilder(64 * 1024);

        for (var code = 0x21; code <= 0xFFFF; code++)
        {
            if (code is >= 0xD800 and <= 0xDFFF)
            {
                continue;
            }

            if (block.Length + 4 > 64 * 1024)
            {
                secrets.Add(block.ToString());
                block.Clear();
            }

            var character = (char)code;
            block.Append(character).Append(character).Append(character).Append(' ');
        }

        if (block.Length > 0)
        {
            secrets.Add(block.ToString());
        }

        secrets.Add("@");
        var redactor = new SecretRedactor(secrets);
        var output = redactor.Redact("@");

        Assert.DoesNotContain("@", output, StringComparison.Ordinal);
        Assert.DoesNotContain("[REDACTED]", redactor.Marker, StringComparison.Ordinal);
        Assert.DoesNotContain(redactor.Marker, "[REDACTED]", StringComparison.Ordinal);
    }

    [Fact]
    public void BatchSeedingRejectsOversizedSecretsAtomically()
    {
        var redactor = new SecretRedactor();
        var oversized = new string('x', SecretRedactor.MaxSecretLength + 1);

        Assert.False(redactor.AddSecrets(["small", oversized]));
        Assert.Equal(0, redactor.Count);
        Assert.False(redactor.AddSecret(oversized));
        Assert.True(redactor.AddSecret("small"));
        Assert.Equal(1, redactor.Count);
        Assert.True(redactor.AddSecrets(["small", "other"]));
        Assert.Equal(2, redactor.Count);
    }

    [Fact]
    public void FlushRedactsSecretsAddedAfterTextWasBuffered()
    {
        var redactor = new SecretRedactor(["aaaa"]);
        var session = redactor.CreateSession();

        Assert.Equal(string.Empty, session.Write("xx"));
        redactor.AddSecret("xx");

        var output = session.Flush();

        Assert.DoesNotContain("xx", output, StringComparison.Ordinal);
        Assert.Equal(redactor.Marker, output);
    }

    [Fact]
    public void DiagnosticsPropertyReRedactsNewlyRegisteredSecrets()
    {
        var redactor = new SecretRedactor();
        var output = new ConsoleOutput(
            TerminalCapabilities.Plain,
            machineReadable: true,
            standardOutput: new StringWriter(),
            standardError: new StringWriter(),
            redactor);

        output.WriteDiagnostic(Diagnostic.Error(DiagnosticCodes.HandlerFailed, "token=late-secret"));
        Assert.Contains("late-secret", output.Diagnostics[0].Message, StringComparison.Ordinal);

        redactor.AddSecret("late-secret");

        Assert.DoesNotContain("late-secret", output.Diagnostics[0].Message, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", output.Diagnostics[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OversizedSecretFailsClosedBeforeTheHandlerRuns()
    {
        var registry = new CommandRegistry();
        registry.Register(CommandBuilder.Create("acme.login", "login")
            .Option("token", option => option.Takes(ValueTypeRef.String).Secret())
            .ToContribution("acme"));

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var called = false;
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Terminal = TerminalCapabilities.Plain,
            StandardOutput = stdout,
            StandardError = stderr,
        });

        app.Handlers.Add(new CommandId("acme.login"), (_, _) =>
        {
            called = true;
            return ValueTask.FromResult(CommandResult.Success);
        });

        var oversized = new string('x', SecretRedactor.MaxSecretLength + 1);
        var exit = await app.RunAsync(
            ["login", "--token", oversized, "--json"],
            TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.False(called);
        Assert.Equal(string.Empty, stderr.ToString());
        var envelope = JsonNode.Parse(stdout.ToString().Trim())!.AsObject();
        Assert.Contains(envelope["diagnostics"]!.AsArray(),
            diagnostic => (string?)diagnostic?["code"] == DiagnosticCodes.SecretRejected);
        Assert.DoesNotContain(oversized, stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void DiagnosticAndNextCommandStringsAreRedacted()
    {
        var redactor = new SecretRedactor(["secret"]);
        var diagnostic = new Diagnostic
        {
            Code = DiagnosticCodes.InvalidValue,
            Severity = DiagnosticSeverity.Error,
            Message = "Bad secret",
            Target = "secret-target",
            Suggestions = ["secret-suggestion"],
            Remedy = "Use secret properly",
            NextCommand = new NextCommand
            {
                Command = "run secret",
                Arguments = ["secret-value"],
                Title = "secret title",
                Reason = "secret reason",
            },
        };

        var safe = redactor.RedactDiagnostic(diagnostic);

        Assert.Equal(DiagnosticCodes.InvalidValue, safe.Code);
        Assert.Equal("Bad [REDACTED]", safe.Message);
        Assert.Equal("[REDACTED]-target", safe.Target);
        Assert.Equal("[REDACTED]-suggestion", safe.Suggestions[0]);
        Assert.Equal("Use [REDACTED] properly", safe.Remedy);
        Assert.Equal("run [REDACTED]", safe.NextCommand!.Command);
        Assert.Equal("[REDACTED]-value", safe.NextCommand.Arguments[0]);
        Assert.Equal("[REDACTED] title", safe.NextCommand.Title);
        Assert.Contains("secret", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DiagnosticDetailsStringsAndKeysAreRedactedRecursively()
    {
        var redactor = new SecretRedactor(["secret"]);
        var details = ParseJson(
            """{"secret":"value secret","items":["secret",2,true,null],"nested":{"secret-key":"secret tail"}}""");
        var diagnostic = new Diagnostic
        {
            Code = DiagnosticCodes.InvalidValue,
            Severity = DiagnosticSeverity.Error,
            Message = "Bad value.",
            Details = details,
        };

        var safe = redactor.RedactDiagnostic(diagnostic);
        var node = JsonNode.Parse(safe.Details!.Value.GetRawText())!.AsObject();

        Assert.Equal("value [REDACTED]", (string?)node["[REDACTED]"]);
        Assert.Null(node["secret"]);
        Assert.Equal("[REDACTED]", (string?)node["items"]![0]);
        Assert.Equal(2, (int?)node["items"]![1]);
        Assert.True((bool?)node["items"]![2]);
        Assert.Null(node["items"]![3]);
        Assert.Equal("[REDACTED] tail", (string?)node["nested"]!["[REDACTED]-key"]);
        Assert.Contains("secret", diagnostic.Details!.Value.GetRawText(), StringComparison.Ordinal);

        var scalar = redactor.RedactDiagnostic(diagnostic with { Details = ParseJson("\"secret\"") });
        Assert.Equal("[REDACTED]", scalar.Details!.Value.GetString());

        Assert.Same(diagnostic, new SecretRedactor().RedactDiagnostic(diagnostic));
    }

    [Fact]
    public async Task SecretValueNeverReachesOutputEnvelopeDiagnosticsOrNextCommands()
    {
        var registry = new CommandRegistry();
        registry.Register(CommandBuilder.Create("acme.login", "login")
            .Option("token", option => option.Takes(ValueTypeRef.String).Secret())
            .ToContribution("acme"));

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Version = "1.0.0",
            StandardOutput = stdout,
            StandardError = stderr,
            Terminal = TerminalCapabilities.Plain,
        });

        app.Handlers.Add(new CommandId("acme.login"), (context, _) =>
        {
            var token = context.Values.GetValue<string>("token");
            context.Output.Write("left " + token[..2]);
            context.Output.Write(token[2..] + " right");
            context.Output.SetData(new JsonObject { ["echo"] = token });
            context.Redaction.AddSecret("dynamic-secret");
            context.Output.WriteLine("dynamic-secret");
            return ValueTask.FromResult(new CommandResult
            {
                ExitCode = 0,
                Diagnostics =
                [
                    new Diagnostic
                    {
                        Code = DiagnosticCodes.HandlerFailed,
                        Severity = DiagnosticSeverity.Warning,
                        Message = "token " + token,
                        Remedy = "rotate " + token,
                        NextCommand = new NextCommand
                        {
                            Command = "login",
                            Arguments = ["--token", token, "dynamic-secret"],
                        },
                        Details = ParseJson(
                            $$"""{"token":"{{token}}","secrets":["dynamic-secret"]}"""),
                    },
                ],
            });
        });

        var exit = await app.RunAsync(
            ["login", "--token", "top-secret-value", "--json"],
            TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        Assert.DoesNotContain("top-secret-value", stdout.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("top-secret-value", stderr.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("dynamic-secret", stdout.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("dynamic-secret", stderr.ToString(), StringComparison.Ordinal);

        var envelope = JsonNode.Parse(stdout.ToString().Trim())!.AsObject();
        Assert.Equal("[REDACTED]", (string?)envelope["data"]!["echo"]);
        var diagnostic = envelope["diagnostics"]!.AsArray()[0]!.AsObject();
        Assert.Equal("token [REDACTED]", (string?)diagnostic["message"]);
        Assert.Equal("rotate [REDACTED]", (string?)diagnostic["remedy"]);
        Assert.Equal("[REDACTED]", (string?)diagnostic["nextCommand"]!["arguments"]![1]);
        Assert.Equal("[REDACTED]", (string?)diagnostic["nextCommand"]!["arguments"]![2]);
        Assert.Equal("[REDACTED]", (string?)diagnostic["details"]!["token"]);
        Assert.Equal("[REDACTED]", (string?)diagnostic["details"]!["secrets"]![0]);
    }

    [Fact]
    public async Task InvalidSecretValueIsMaskedInBindingDiagnostic()
    {
        var registry = new CommandRegistry();
        registry.Register(CommandBuilder.Create("acme.login", "login")
            .Option("token", option => option.Takes(ValueTypeRef.Int32).Secret())
            .ToContribution("acme"));

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Terminal = TerminalCapabilities.Plain,
            StandardOutput = stdout,
            StandardError = stderr,
        });

        var exit = await app.RunAsync(
            ["login", "--token", "super-secret-number"],
            TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.DoesNotContain("super-secret-number", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("RCL1006", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SecretArgumentIsRedactedFromDescribeValues()
    {
        var registry = new CommandRegistry();
        registry.Register(CommandBuilder.Create("acme.login", "login")
            .Argument("token", argument => argument.Secret())
            .ToContribution("acme"));

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Terminal = TerminalCapabilities.Plain,
            StandardOutput = stdout,
            StandardError = stderr,
        });

        app.Handlers.Add(new CommandId("acme.login"), context =>
        {
            context.Output.SetData(context.DescribeValues());
            context.Output.WriteLine("token=" + context.Values.GetValue<string>("token"));
            return 0;
        });

        var exit = await app.RunAsync(["login", "argument-secret", "--json"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        Assert.DoesNotContain("argument-secret", stdout.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("argument-secret", stderr.ToString(), StringComparison.Ordinal);
        var envelope = JsonNode.Parse(stdout.ToString().Trim())!.AsObject();
        Assert.Equal("[REDACTED]", (string?)envelope["data"]!["token"]!["value"]);
    }

    [Fact]
    public void DeepDiagnosticDetailsAreRedactedWithoutHittingTheDefaultParseDepth()
    {
        const int depth = 90;
        var builder = new StringBuilder();

        for (var index = 0; index < depth; index++)
        {
            builder.Append("{\"nested\":");
        }

        builder.Append("\"secret\"");

        for (var index = 0; index < depth; index++)
        {
            builder.Append('}');
        }

        using var document = JsonDocument.Parse(
            builder.ToString(),
            new JsonDocumentOptions { MaxDepth = 200 });
        var diagnostic = new Diagnostic
        {
            Code = DiagnosticCodes.InvalidValue,
            Severity = DiagnosticSeverity.Error,
            Message = "Bad value.",
            Details = document.RootElement,
        };

        var safe = new SecretRedactor(["secret"]).RedactDiagnostic(diagnostic);

        Assert.NotNull(safe.Details);
        Assert.DoesNotContain("\"secret\"", safe.Details!.Value.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", safe.Details!.Value.GetRawText(), StringComparison.Ordinal);
        var serialized = JsonSerializer.Serialize(safe, CommandModelJson.Options);
        Assert.DoesNotContain("secret", serialized, StringComparison.Ordinal);
    }

    [Fact]
    public void DiagnosticDetailsRedactionPreservesDuplicateKeys()
    {
        var diagnostic = new Diagnostic
        {
            Code = DiagnosticCodes.InvalidValue,
            Severity = DiagnosticSeverity.Error,
            Message = "Bad value.",
            Details = ParseJson("""{"k":"secret","k":"plain"}"""),
        };

        var safe = new SecretRedactor(["secret"]).RedactDiagnostic(diagnostic);

        Assert.Equal("""{"k":"[REDACTED]","k":"plain"}""", safe.Details!.Value.GetRawText());
    }

    [Fact]
    public void DeepDiagnosticDetailsBeyondTheModelDepthAreRedactedIteratively()
    {
        const int depth = 256;
        var builder = new StringBuilder();

        for (var index = 0; index < depth; index++)
        {
            builder.Append("{\"nested\":");
        }

        builder.Append("\"secret\"");

        for (var index = 0; index < depth; index++)
        {
            builder.Append('}');
        }

        var diagnostic = new Diagnostic
        {
            Code = DiagnosticCodes.InvalidValue,
            Severity = DiagnosticSeverity.Error,
            Message = "Bad value.",
            Details = ParseJson(builder.ToString(), depth + 16),
        };

        var safe = new SecretRedactor(["secret"]).RedactDiagnostic(diagnostic);

        Assert.NotNull(safe.Details);
        Assert.DoesNotContain("secret", safe.Details!.Value.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", safe.Details!.Value.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public void DeepDiagnosticDetailsCompareAndHashWithoutRecursing()
    {
        const int depth = 512;
        static string Nest(string leaf)
        {
            var builder = new StringBuilder();

            for (var index = 0; index < depth; index++)
            {
                builder.Append("[{\"n\":");
            }

            builder.Append(leaf);

            for (var index = 0; index < depth; index++)
            {
                builder.Append("}]");
            }

            return builder.ToString();
        }

        var original = Diagnostic.Error(DiagnosticCodes.InvalidValue, "Bad value.") with
        {
            Details = ParseJson(Nest("7"), (depth * 2) + 16),
        };
        var same = Diagnostic.Error(DiagnosticCodes.InvalidValue, "Bad value.") with
        {
            Details = ParseJson(Nest("7"), (depth * 2) + 16),
        };
        var changed = Diagnostic.Error(DiagnosticCodes.InvalidValue, "Bad value.") with
        {
            Details = ParseJson(Nest("8"), (depth * 2) + 16),
        };

        Assert.Equal(original.Details!.Value.GetRawText(), same.Details!.Value.GetRawText());
        Assert.Equal(original, same);
        Assert.Equal(original.GetHashCode(), same.GetHashCode());
        Assert.NotEqual(original, changed);
    }

    private static JsonElement ParseJson(string json, int maxDepth)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = maxDepth });
        return document.RootElement.Clone();
    }

    private static JsonElement ParseJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
