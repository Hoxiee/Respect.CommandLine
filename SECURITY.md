# Security policy

## Reporting

Report a vulnerability privately through GitHub's **Report a vulnerability** button on the
Security tab, not as a public issue. Expect an acknowledgement within a few days.

## Supported versions

| Version | Security fixes |
|---|---|
| `1.0.x` | Yes |
| `< 1.0` | No |

Fixes go to the current supported 1.0.x release; earlier releases are not patched separately.

## What is in scope

The framework parses untrusted input by nature — a command line is whatever the user typed — and
it renders that input back into text. In scope:

- A crash, hang, or unbounded allocation from any input to the parser or the completion engine.
- Any escape from the `--json` envelope: output that breaks the document, or injects into it.
- A completion script that lets a crafted command line run something in the user's shell. These
  scripts are text substituted with a program name that is validated, not escaped, precisely
  because escaping into four shells correctly is not a thing to attempt.
- A registry bug that violates documented contribution attribution or conflict-resolution rules.
- An MCP protocol-stream break: anything other than a valid JSON-RPC message written to the stdio
  channel by `mcp serve`, or a tool result that bypasses the documented redaction boundary.
- An MCP security-policy bypass: a tool excluded by `AllowedTools`, `DeniedTools`, or
  `ReadOnlyMode` still being listed, readable through `respect://commands/{id}`, or executed; a
  destructive tool executing without an accepted host or client confirmation; a confirmation
  state being reusable, transferable between tool calls, or accepted after expiry; or a declared
  secret or passthrough value appearing in a confirmation message or audit event.

The MCP server executes the host's own commands with the host process's permissions. Tool
annotations and security classifications (`readOnlyHint`, `destructiveHint`, `ReadOnlyMode`, and
the rest) are declarative metadata, not an enforced sandbox; handlers must honor their declared
effects. A client is untrusted input just like a terminal user. The host owns confirmation policy,
the audit sink, and any additional authorization; `McpJsonLinesAuditSink` should never be pointed at
standard output, which is the MCP protocol channel.

`Respect.CommandLine.Mcp.AspNetCore` serves the same protocol over HTTP and adds request-boundary
checks: Host allowlist, Origin allowlist (same-origin by default), body-size limit, optional
authorization hook, and disconnect cancellation. TLS termination, CORS, rate limiting, and
distributed session storage are host responsibilities; sessions and pending confirmations are
process-local. Do not expose an HTTP endpoint without authentication/network controls appropriate
to the deployment.

The `respect-migrate` migration scanner reads untrusted source trees: it rejects symlink/reparse
targets, skips symlink/oversized/unreadable files into the report's `skippedFiles`, bounds file
reads and snippets, sanitizes control characters for terminal/Markdown output, and refuses to
overwrite or follow symlinks for `--output` without `--force`. Report files and JSON output can
contain source snippets; treat them as source code.

## The plugin boundary, stated plainly

**A loaded plugin is code running in your process with your privileges.** There is no sandbox, and
none is planned. `AssemblyLoadContext` isolates *assembly versions*, not *authority*: a plugin can
read your files, open sockets, and call anything the host can.

The contract version check is a compatibility check. It is not a trust check.

So a host must decide what it will load before it loads it — a signature, a manifest, a directory
only an administrator can write to. Deciding that is the host's job, which is why this framework
ships no loader.

Most applications should never cross this boundary. A static CLI that only calls
`CommandRegistry.Register` has no plugin discovery path and does not execute third-party command
providers through Respect.CommandLine.

A plugin doing something unwanted after you chose to load it is not a vulnerability in this
framework. A plugin doing something unwanted *without* being loaded, or through a path the
documentation says is safe, is — please report it.
