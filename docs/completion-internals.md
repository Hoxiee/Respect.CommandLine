# Completion: shell script internals

Only worth reading if you are debugging a script or porting to a new shell. The engine, the
protocol and the API are in [completion.md](completion.md).

Every script does the same three things: truncate the line at the cursor, call
`completion complete`, and translate the trailer into whatever its shell calls "also add files"
and "do not add a space". Everything below is the part that reading the shell documentation did
not reveal and running it did.

## bash: the word is not the word

readline replaces **the text after the last `COMP_WORDBREAKS` character in the word**, not
`COMP_WORDS[COMP_CWORD]`. The default value of `COMP_WORDBREAKS` contains `=` and `:`, so for
`--output=‸` readline is about to replace the empty string after the `=`, while `COMP_WORDS`
reports `=` as a word of its own. Candidates arrive spelled in full, so returning them
unmodified inserts `--output=--output=out`.

The script therefore reads the word off `COMP_LINE`, walks it backwards for the last break
character, and strips that prefix from every candidate — `__ltrim_colon_completions`
generalized to every break character. Paths are collected in a separate array from the
program's items precisely so each candidate is trimmed exactly once; `--output=/ho` is
completed against `/ho`, with the `--output=` stem put back before the trim, because `:` is
both a break character and an ordinary character in a filename. `compopt -o default` — real
readline filename completion, better at quoting than anything reimplemented here — is used
only when nothing was trimmed, since it completes the fragment readline split off rather than
the word being typed. A word quoted around a space is the one case this misreads; bash
misreads it too.

Candidates are shell syntax, not raw text: bash returns each program candidate through
`printf %q`, so `$()`, backticks, glob brackets, and quotes arrive inert, and wraps an ordinary
candidate in the quote the user already opened. PowerShell passes every inserted value through a
single-quoting helper that rejects smart quotes and doubles embedded single quotes before a
candidate, path, or command name reaches `$COMPREPLY`-equivalent output.

## zsh: three separate traps

- `compadd -d array` replaces what is **listed**, not what is inserted, so the display strings
  have to carry the value themselves: `value  -- description`, padded to a common width with
  `${(r:width:)value}`. `_describe` would do this, and is deliberately not used, because it
  splits on `:`, which is legal in a provider's values.
- `compset -P '*='` is needed before `_files` so a path completes against what follows the
  `=`, and it must come **after** `compadd`, whose items are full spellings.
- An autoloaded `#compdef` file has to **run** the function on that first load — the
  `$zsh_eval_context[-1] == loadautofunc` branch — or the first Tab in every new shell defines
  the function and answers nothing, and the second Tab works. Two presses looks like a slow
  program rather than a bug, which is why it survives in so many scripts.

## fish and PowerShell

Both split a `--name=value` token, complete against the value, and put the stem back on each
candidate, for the same reason bash does. In PowerShell, `$lines[0..-1]` is the **whole**
array rather than an empty one, so dropping the trailer needs an explicit `Count` guard —
without it an answer that is nothing but a trailer offers the trailer as a candidate.

fish rejects a frontend response whose trailer is not a numeric directive, just as bash and zsh
do; accepting `:foo` would let an unrelated colon-prefixed line become a trailer. PowerShell
also preserves the command text up to the cursor from the root AST (the command AST extent trims
trailing spaces), splits an empty or trailing-separator path without `Split-Path` throwing, keeps
directories descendable under a file pattern, accepts both Windows separators when splitting a
path, and single-quotes `@`-splatting and `--%` stop-parsing candidates. The verification status of
each script is in [completion.md](completion.md).
