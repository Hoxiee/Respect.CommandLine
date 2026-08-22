# Security policy

## Reporting

Report a vulnerability privately through GitHub's **Report a vulnerability** button on the
Security tab, not as a public issue. Expect an acknowledgement within a few days.

While `0.x`, fixes go to the current release only.

## What is in scope

The framework parses untrusted input by nature — a command line is whatever the user typed — and
it renders that input back into text. In scope:

- A crash, hang, or unbounded allocation from any input to the parser or the completion engine.
- Any escape from the `--json` envelope: output that breaks the document, or injects into it.
- A completion script that lets a crafted command line run something in the user's shell. These
  scripts are text substituted with a program name that is validated, not escaped, precisely
  because escaping into four shells correctly is not a thing to attempt.
- A plugin loaded through the documented contract reading or writing what the host did not offer
  it, *given the boundary below*.

## The plugin boundary, stated plainly

**A loaded plugin is code running in your process with your privileges.** There is no sandbox, and
none is planned. `AssemblyLoadContext` isolates *assembly versions*, not *authority*: a plugin can
read your files, open sockets, and call anything the host can.

The contract version check is a compatibility check. It is not a trust check.

So a host must decide what it will load before it loads it — a signature, a manifest, a directory
only an administrator can write to. Deciding that is the host's job, which is why this framework
ships no loader.

A plugin doing something unwanted after you chose to load it is not a vulnerability in this
framework. A plugin doing something unwanted *without* being loaded, or through a path the
documentation says is safe, is — please report it.
