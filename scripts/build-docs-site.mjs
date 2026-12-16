#!/usr/bin/env node
// Builds docs-site/_site from docs-site/index.md and the repository's docs/*.md files.
// Uses Node builtins only. Run with: node scripts/build-docs-site.mjs

import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(scriptDir, "..");
const docsDir = path.join(repoRoot, "docs");
const siteDir = path.join(repoRoot, "docs-site");
const outDir = path.join(siteDir, "_site");
const assetsSourceDir = path.join(siteDir, "assets");
const indexSource = path.join(siteDir, "index.md");
const repoBlobBase = "https://github.com/Hoxiee/Respect.CommandLine/blob/master/";
const repoTreeBase = "https://github.com/Hoxiee/Respect.CommandLine/tree/master/";

const groupOrder = [
  "Start here",
  "AI & integration",
  "Extensibility & migration",
  "Output & runtime",
  "Project reference",
  "More guides",
];

const pageMetadata = {
  index: { label: "Overview", group: "Start here", order: 0 },
  "getting-started": { label: "Getting started", group: "Start here", order: 10 },
  cookbook: { label: "Cookbook", group: "Start here", order: 20 },
  showcase: { label: "Showcase", group: "Start here", order: 25 },
  mcp: { label: "MCP server", group: "AI & integration", order: 30 },
  "mcp-http": { label: "MCP over HTTP", group: "AI & integration", order: 32 },
  "mcp-conformance": { label: "MCP conformance", group: "AI & integration", order: 34 },
  completion: { label: "Shell completion", group: "AI & integration", order: 40 },
  "completion-cache": { label: "Cached completion", group: "AI & integration", order: 42 },
  "completion-internals": { label: "Completion internals", group: "AI & integration", order: 44 },
  plugins: { label: "Plugins", group: "Extensibility & migration", order: 50 },
  "out-of-process": { label: "Out-of-process", group: "Extensibility & migration", order: 52 },
  migration: { label: "Migration", group: "Extensibility & migration", order: 54 },
  "migration-tool": { label: "Migration tool", group: "Extensibility & migration", order: 54 },
  analyzers: { label: "Analyzers", group: "Extensibility & migration", order: 56 },
  "json-output": { label: "JSON output", group: "Output & runtime", order: 60 },
  diagnostics: { label: "Diagnostics", group: "Output & runtime", order: 62 },
  "help-output": { label: "Help output", group: "Output & runtime", order: 64 },
  testing: { label: "Testing", group: "Output & runtime", order: 66 },
  observability: { label: "Observability", group: "Output & runtime", order: 68 },
  architecture: { label: "Architecture", group: "Project reference", order: 70 },
  schema: { label: "JSON Schema", group: "Project reference", order: 72 },
  benchmarks: { label: "Benchmarks", group: "Project reference", order: 74 },
  "system-command-line-compatibility": {
    label: "System.CommandLine compatibility",
    group: "Project reference",
    order: 76,
  },
  versioning: { label: "Versioning", group: "Project reference", order: 78 },
  releasing: { label: "Releasing", group: "Project reference", order: 80 },
  roadmap: { label: "Roadmap", group: "Project reference", order: 82 },
};

const rootPages = [{ file: "ROADMAP.md", key: "roadmap", outputPath: "roadmap.html", fallbackTitle: "Roadmap" }];

function toPosix(value) {
  return value.split(path.sep).join("/");
}

function escapeHtml(value) {
  return String(value)
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;")
    .replaceAll("'", "&#39;");
}

function decodeHtmlEntities(value) {
  return value
    .replaceAll("&amp;", "&")
    .replaceAll("&lt;", "<")
    .replaceAll("&gt;", ">")
    .replaceAll("&quot;", '"')
    .replaceAll("&#39;", "'");
}

function escapeRegExp(value) {
  return value.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
}

function walkFiles(directory) {
  const entries = [];

  if (!fs.existsSync(directory)) {
    return entries;
  }

  for (const entry of fs.readdirSync(directory, { withFileTypes: true }).sort((a, b) => a.name.localeCompare(b.name))) {
    const fullPath = path.join(directory, entry.name);

    if (entry.isDirectory()) {
      entries.push(...walkFiles(fullPath));
    } else if (entry.isFile()) {
      entries.push(fullPath);
    }
  }

  return entries;
}

function stripMarkdownInline(text) {
  return text
    .replace(/`([^`]*)`/g, "$1")
    .replace(/!\[([^\]]*)\]\([^)]*\)/g, "$1")
    .replace(/\[([^\]]*)\]\([^)]*\)/g, "$1")
    .replace(/<[^>]+>/g, "")
    .replace(/[*_~]/g, "")
    .replace(/\\([\\`*_{}[\]()#+\-.!|>~])/g, "$1")
    .replace(/\s+/g, " ")
    .trim();
}

function slugBase(text) {
  return stripMarkdownInline(text)
    .toLowerCase()
    .replace(/[^\p{L}\p{N}\s-]/gu, "")
    .trim()
    .replace(/\s+/g, "-");
}

function extractTitle(markdown, fallback) {
  let inFence = false;

  for (const line of markdown.replace(/\r\n?/g, "\n").split("\n")) {
    if (/^\s{0,3}(`{3,}|~{3,})/.test(line)) {
      inFence = !inFence;
      continue;
    }

    if (!inFence) {
      const match = /^#\s+(.*?)(?:\s+#+)?\s*$/.exec(line);

      if (match) {
        return stripMarkdownInline(match[1]);
      }
    }
  }

  return fallback;
}

function extractDescription(markdown) {
  const lines = markdown.replace(/\r\n?/g, "\n").split("\n");
  const paragraph = [];
  let inFence = false;
  let sawHeading = false;

  for (let index = 0; index < lines.length; index++) {
    const line = lines[index];

    if (/^\s{0,3}(`{3,}|~{3,})/.test(line)) {
      if (paragraph.length > 0) {
        break;
      }

      inFence = !inFence;
      continue;
    }

    if (inFence) {
      continue;
    }

    if (/^\s*#{1,6}\s+/.test(line)) {
      if (paragraph.length > 0) {
        break;
      }

      sawHeading = true;
      continue;
    }

    if (/^\s*$/.test(line)) {
      if (paragraph.length > 0) {
        break;
      }

      continue;
    }

    if (!sawHeading) {
      continue;
    }

    if (/^\s*(?:[-*+]|\d+[.)])\s+/.test(line) || /^\s*>/.test(line) || /^\s*<!--/.test(line)) {
      if (paragraph.length > 0) {
        break;
      }

      continue;
    }

    if (line.trimStart().startsWith("|")) {
      continue;
    }

    paragraph.push(line.trim());
  }

  const text = stripMarkdownInline(paragraph.join(" "));

  if (text.length <= 160) {
    return text;
  }

  return text.slice(0, 157).trimEnd() + "...";
}

function inferGroup(key) {
  const base = path.posix.basename(key);

  if (/^mcp/.test(base) || /^completion/.test(base)) {
    return "AI & integration";
  }

  if (/^(plugin|out-of-process|migrat|analyz)/.test(base)) {
    return "Extensibility & migration";
  }

  if (/^(json|diagnostics|help|testing|observability)/.test(base)) {
    return "Output & runtime";
  }

  if (/^(architecture|schema|benchmarks|system-command-line|versioning|releas)/.test(base)) {
    return "Project reference";
  }

  return "More guides";
}

function relativeLink(fromOutput, toOutput) {
  let relative = path.posix.relative(path.posix.dirname(fromOutput), toOutput);

  if (relative === "") {
    relative = path.posix.basename(toOutput);
  }

  return relative;
}

function assetsPrefix(outputPath) {
  const depth = outputPath.split("/").length - 1;
  return depth === 0 ? "" : "../".repeat(depth);
}

function readPageSources() {
  const docFiles = walkFiles(docsDir)
    .map((fullPath) => toPosix(path.relative(docsDir, fullPath)))
    .filter((relativePath) => relativePath.endsWith(".md"))
    .sort();
  const hasMigrationDoc = docFiles.includes("migration.md");
  const pages = [];

  const indexMarkdown = fs.readFileSync(indexSource, "utf8");
  pages.push({
    sourcePath: indexSource,
    repoRel: "docs-site/index.md",
    sourceRel: "docs-site/index.md",
    key: "index",
    isIndex: true,
    outputPath: "index.html",
    markdown: indexMarkdown,
    title: extractTitle(indexMarkdown, "Overview"),
    description: extractDescription(indexMarkdown),
  });

  for (const rootPage of rootPages) {
    const sourcePath = path.join(repoRoot, rootPage.file);

    if (!fs.existsSync(sourcePath)) {
      continue;
    }

    const markdown = fs.readFileSync(sourcePath, "utf8");
    pages.push({
      sourcePath,
      repoRel: rootPage.file,
      sourceRel: rootPage.file,
      key: rootPage.key,
      isIndex: false,
      outputPath: rootPage.outputPath,
      markdown,
      title: extractTitle(markdown, rootPage.fallbackTitle),
      description: extractDescription(markdown),
    });
  }

  for (const docRel of docFiles) {
    const sourcePath = path.join(docsDir, ...docRel.split("/"));
    const markdown = fs.readFileSync(sourcePath, "utf8");
    let key;
    let outputPath;

    if (docRel === "migration-tool.md" && !hasMigrationDoc) {
      key = "migration";
      outputPath = "migration.html";
    } else if (docRel.endsWith("/README.md")) {
      const directory = docRel.slice(0, -"/README.md".length);
      key = directory;
      outputPath = directory + "/index.html";
    } else if (docRel === "README.md") {
      key = "readme";
      outputPath = "readme.html";
    } else {
      const withoutExtension = docRel.slice(0, -3);
      key = withoutExtension.includes("/") ? withoutExtension.replaceAll("/", "-") : withoutExtension;
      outputPath = withoutExtension + ".html";
    }

    const fallbackTitle = path.posix.basename(docRel, ".md").replace(/[-_]+/g, " ");
    const title = extractTitle(markdown, fallbackTitle);
    pages.push({
      sourcePath,
      repoRel: "docs/" + docRel,
      sourceRel: "docs/" + docRel,
      key,
      isIndex: false,
      outputPath,
      markdown,
      title,
      description: extractDescription(markdown),
    });
  }

  const seenOutputs = new Set();

  for (const page of pages) {
    if (seenOutputs.has(page.outputPath)) {
      throw new Error(`Two pages map to the same output path: ${page.outputPath}`);
    }

    seenOutputs.add(page.outputPath);
  }

  for (const page of pages) {
    const base = path.posix.basename(page.key);
    const preset = pageMetadata[page.key] ?? pageMetadata[base] ?? {};
    page.label = preset.label ?? page.title;
    page.group = preset.group ?? inferGroup(page.key);
    page.order = preset.order ?? 500;
  }

  pages.sort((left, right) => {
    const groupDelta = groupOrder.indexOf(left.group) - groupOrder.indexOf(right.group);

    if (groupDelta !== 0) {
      return groupDelta;
    }

    return left.order - right.order || left.label.localeCompare(right.label);
  });

  return pages;
}

function createLinkResolver(page, sourcePagesByRepoRel, copiedAssets, outputSet) {
  return (rawHref) => {
    if (!rawHref || rawHref.startsWith("#")) {
      return rawHref;
    }

    if (/^(?:[a-zA-Z][a-zA-Z0-9+.-]*:|\/\/)/.test(rawHref)) {
      return rawHref;
    }

    const hashIndex = rawHref.indexOf("#");
    const pathPart = hashIndex === -1 ? rawHref : rawHref.slice(0, hashIndex);
    const fragment = hashIndex === -1 ? "" : rawHref.slice(hashIndex);

    if (!pathPart) {
      return rawHref;
    }

    let decodedPath = pathPart;

    try {
      decodedPath = decodeURIComponent(pathPart);
    } catch {
      decodedPath = pathPart;
    }

    if (decodedPath.endsWith(".html")) {
      const candidate = path.posix.normalize(
        path.posix.join(path.posix.dirname(page.outputPath), decodedPath),
      );

      if (outputSet.has(candidate)) {
        return relativeLink(page.outputPath, candidate) + fragment;
      }

      return rawHref;
    }

    const baseDir = path.posix.dirname(page.repoRel);
    const normalized = path.posix.normalize(path.posix.join(baseDir, decodedPath));

    if (normalized.startsWith("..")) {
      return rawHref;
    }

    const targetPage = sourcePagesByRepoRel.get(normalized);

    if (targetPage) {
      return relativeLink(page.outputPath, targetPage.outputPath) + fragment;
    }

    const copiedAsset = copiedAssets.get(normalized);

    if (copiedAsset) {
      return relativeLink(page.outputPath, copiedAsset) + fragment;
    }

    const repoPath = path.join(repoRoot, ...normalized.split("/"));

    if (fs.existsSync(repoPath)) {
      const isDirectory = fs.statSync(repoPath).isDirectory();
      const base = isDirectory ? repoTreeBase : repoBlobBase;
      return base + encodeURI(normalized) + fragment;
    }

    return rawHref;
  };
}

function matchLink(text, start) {
  let depth = 0;
  let index = start;

  for (; index < text.length; index++) {
    const character = text[index];

    if (character === "\\") {
      index++;
      continue;
    }

    if (character === "`") {
      let run = 1;

      while (text[index + run] === "`") {
        run++;
      }

      const close = text.indexOf("`".repeat(run), index + run);

      if (close !== -1) {
        index = close + run - 1;
        continue;
      }
    }

    if (character === "[") {
      depth++;
    } else if (character === "]") {
      depth--;

      if (depth === 0) {
        break;
      }
    }
  }

  if (depth !== 0 || text[index + 1] !== "(") {
    return null;
  }

  const label = text.slice(start + 1, index);
  let cursor = index + 2;

  while (cursor < text.length && /\s/.test(text[cursor])) {
    cursor++;
  }

  let destination = "";

  if (text[cursor] === "<") {
    const end = text.indexOf(">", cursor + 1);

    if (end === -1) {
      return null;
    }

    destination = text.slice(cursor + 1, end);
    cursor = end + 1;
  } else {
    const destinationStart = cursor;
    let parens = 0;

    for (; cursor < text.length; cursor++) {
      const character = text[cursor];

      if (character === "\\" && cursor + 1 < text.length) {
        cursor++;
        continue;
      }

      if (character === "(") {
        parens++;
        continue;
      }

      if (character === ")") {
        if (parens === 0) {
          break;
        }

        parens--;
        continue;
      }

      if (/\s/.test(character) && parens === 0) {
        break;
      }
    }

    destination = text.slice(destinationStart, cursor);
  }

  let title = null;

  while (cursor < text.length && /\s/.test(text[cursor])) {
    cursor++;
  }

  if (text[cursor] === '"' || text[cursor] === "'") {
    const quote = text[cursor++];
    const titleStart = cursor;

    while (cursor < text.length && text[cursor] !== quote) {
      if (text[cursor] === "\\") {
        cursor++;
      }

      cursor++;
    }

    if (cursor < text.length) {
      title = text.slice(titleStart, cursor);
      cursor++;
    }
  }

  while (cursor < text.length && /\s/.test(text[cursor])) {
    cursor++;
  }

  if (text[cursor] !== ")") {
    return null;
  }

  return { label, destination, title, end: cursor + 1 };
}

function renderInline(text, context) {
  const tokens = [];
  const stash = (html) => {
    const token = `\u0000${tokens.length}\u0000`;
    tokens.push(html);
    return token;
  };
  let output = "";
  let index = 0;

  while (index < text.length) {
    const character = text[index];

    if (character === "\\" && index + 1 < text.length && /[\\`*_{}[\]()#+\-.!|>~]/.test(text[index + 1])) {
      output += stash(escapeHtml(text[index + 1]));
      index += 2;
      continue;
    }

    if (character === "`") {
      let run = 1;

      while (text[index + run] === "`") {
        run++;
      }

      const close = text.indexOf("`".repeat(run), index + run);

      if (close !== -1) {
        let code = text.slice(index + run, close);

        if (code.length >= 2 && code.startsWith(" ") && code.endsWith(" ") && code.trim().length > 0) {
          code = code.slice(1, -1);
        }

        output += stash(`<code>${escapeHtml(code)}</code>`);
        index = close + run;
        continue;
      }
    }

    if (character === "!" && text[index + 1] === "[") {
      const image = matchLink(text, index + 1);

      if (image) {
        const source = context.resolveLink(image.destination);
        output += stash(
          `<img src="${escapeHtml(source)}" alt="${escapeHtml(stripMarkdownInline(image.label))}" loading="lazy">`,
        );
        index = image.end;
        continue;
      }
    }

    if (character === "[") {
      const link = matchLink(text, index);

      if (link) {
        const destination = context.resolveLink(link.destination);
        const isExternal = /^(?:https?:|mailto:)/i.test(link.destination);
        const title = link.title ? ` title="${escapeHtml(link.title)}"` : "";
        const external = isExternal ? ' target="_blank" rel="noopener noreferrer"' : "";
        output += stash(
          `<a href="${escapeHtml(destination)}"${title}${external}>${renderInline(link.label, context)}</a>`,
        );
        index = link.end;
        continue;
      }
    }

    if (character === "<") {
      const anchor = /^<a\s+id="([A-Za-z0-9_-]+)"\s*><\/a>/.exec(text.slice(index));

      if (anchor) {
        output += stash(`<a id="${anchor[1]}"></a>`);
        index += anchor[0].length;
        continue;
      }

      const match = /^<((?:https?:\/\/|mailto:)[^>\s]+)>/i.exec(text.slice(index));

      if (match) {
        const destination = match[1];
        output += stash(
          `<a href="${escapeHtml(destination)}" target="_blank" rel="noopener noreferrer">${escapeHtml(destination.replace(/^mailto:/i, ""))}</a>`,
        );
        index += match[0].length;
        continue;
      }
    }

    output += character;
    index++;
  }

  output = escapeHtml(output);
  output = output
    .replace(/~~(?=\S)([\s\S]*?\S)~~/g, "<del>$1</del>")
    .replace(/\*\*(?=\S)([\s\S]*?\S)\*\*/g, "<strong>$1</strong>")
    .replace(/__(?=\S)([\s\S]*?\S)__/g, "<strong>$1</strong>")
    .replace(/(^|[^*])\*(?=\S)([^*]*?\S)\*(?!\*)/g, "$1<em>$2</em>")
    .replace(/(^|[^\w])_(?=\S)([^_]*?\S)_(?!\w)/g, "$1<em>$2</em>");

  return output.replace(/\u0000(\d+)\u0000/g, (_, tokenIndex) => tokens[Number(tokenIndex)]);
}

function splitTableRow(line) {
  let content = line.trim();

  if (content.startsWith("|")) {
    content = content.slice(1);
  }

  if (content.endsWith("|") && !content.endsWith("\\|")) {
    content = content.slice(0, -1);
  }

  const cells = [];
  let current = "";
  let inCode = false;

  for (let index = 0; index < content.length; index++) {
    const character = content[index];

    if (character === "\\" && content[index + 1] === "|") {
      current += "|";
      index++;
      continue;
    }

    if (character === "`") {
      let run = 1;

      while (content[index + run] === "`") {
        run++;
      }

      inCode = !inCode;
      current += "`".repeat(run);
      index += run - 1;
      continue;
    }

    if (character === "|" && !inCode) {
      cells.push(current);
      current = "";
      continue;
    }

    current += character;
  }

  cells.push(current);
  return cells.map((cell) => cell.trim());
}

function isTableSeparator(line) {
  if (!line.includes("-")) {
    return false;
  }

  const cells = splitTableRow(line);

  return cells.length > 0 && cells.every((cell) => /^:?-{3,}:?$/.test(cell.trim()));
}

function startsBlock(lines, index) {
  const line = lines[index];

  if (/^\s*$/.test(line)) {
    return true;
  }

  if (/^\s{0,3}(`{3,}|~{3,})/.test(line)) {
    return true;
  }

  if (/^\s{0,3}#{1,6}\s+/.test(line)) {
    return true;
  }

  if (/^\s{0,3}((\*\s*){3,}|(-\s*){3,}|(_\s*){3,})$/.test(line)) {
    return true;
  }

  if (/^\s{0,3}>/.test(line)) {
    return true;
  }

  if (/^\s*(?:[-*+]|\d+[.)])\s+/.test(line)) {
    return true;
  }

  if (/^\s*<!--/.test(line)) {
    return true;
  }

  if (line.includes("|") && index + 1 < lines.length && isTableSeparator(lines[index + 1])) {
    return true;
  }

  return false;
}

function renderList(lines, start, context) {
  const first = /^(\s*)([-*+]|\d+[.)])\s+/.exec(lines[start]);
  const baseIndent = first[1].length;
  const ordered = /^\d/.test(first[2]);
  const items = [];
  let index = start;

  while (index < lines.length) {
    const line = lines[index];

    if (/^\s*$/.test(line)) {
      let next = index + 1;

      while (next < lines.length && /^\s*$/.test(lines[next])) {
        next++;
      }

      if (next >= lines.length) {
        index = next;
        break;
      }

      const candidate = lines[next];
      const marker = /^(\s*)([-*+]|\d+[.)])\s+/.exec(candidate);
      const indent = candidate.match(/^\s*/)[0].length;

      if ((marker && indent >= baseIndent) || (!marker && indent >= baseIndent + 2)) {
        if (items.length > 0) {
          items[items.length - 1].push("");
        }

        index = next;
        continue;
      }

      index = next;
      break;
    }

    const marker = /^(\s*)([-*+]|\d+[.)])\s+(.*)$/.exec(line);
    const indent = line.match(/^\s*/)[0].length;

    if (marker && indent === baseIndent) {
      items.push([marker[3]]);
      index++;
      continue;
    }

    if (marker && indent > baseIndent) {
      if (items.length === 0) {
        break;
      }

      const strip = Math.min(indent, baseIndent + 2);
      items[items.length - 1].push(line.slice(strip));
      index++;
      continue;
    }

    if (indent >= baseIndent + 2 && items.length > 0) {
      const strip = Math.min(indent, baseIndent + 2);
      items[items.length - 1].push(line.slice(strip));
      index++;
      continue;
    }

    break;
  }

  const tag = ordered ? "ol" : "ul";
  const startNumber = Number.parseInt(first[2], 10);
  const startAttribute = ordered && startNumber !== 1 ? ` start="${startNumber}"` : "";
  const renderedItems = items
    .map((content) => `<li>${renderBlocks(content, context)}</li>`)
    .join("\n");

  return { html: `<${tag}${startAttribute}>\n${renderedItems}\n</${tag}>`, next: index };
}

function renderBlocks(lines, context) {
  const output = [];
  let index = 0;

  while (index < lines.length) {
    const line = lines[index];

    if (/^\s*$/.test(line)) {
      index++;
      continue;
    }

    if (/^\s*<!--/.test(line)) {
      while (index < lines.length && !lines[index].includes("-->")) {
        index++;
      }

      index++;
      continue;
    }

    const fence = /^\s{0,3}(`{3,}|~{3,})(.*)$/.exec(line);

    if (fence) {
      const fenceCharacter = fence[1][0];
      const fenceLength = fence[1].length;
      const language = fence[2].trim().split(/\s+/)[0] ?? "";
      const closing = new RegExp(`^\\s{0,3}${escapeRegExp(fenceCharacter)}{${fenceLength},}\\s*$`);
      const codeLines = [];
      index++;

      while (index < lines.length) {
        if (closing.test(lines[index])) {
          index++;
          break;
        }

        codeLines.push(lines[index]);
        index++;
      }

      const safeLanguage = language.replace(/[^A-Za-z0-9_+#.-]/g, "");
      const attributes = language ? ` data-lang="${escapeHtml(language)}"` : "";
      const className = safeLanguage ? ` class="language-${escapeHtml(safeLanguage)}"` : "";
      output.push(`<pre${attributes}><code${className}>${escapeHtml(codeLines.join("\n"))}</code></pre>`);
      continue;
    }

    const heading = /^\s{0,3}(#{1,6})\s+(.*?)(?:\s+#+)?\s*$/.exec(line);

    if (heading) {
      const level = heading[1].length;
      const raw = heading[2].trim();
      const identity = context.uniqueId(slugBase(raw));

      if (level === 2 || level === 3) {
        context.headings.push({
          level,
          id: identity,
          text: stripMarkdownInline(raw),
        });
      }

      output.push(`<h${level} id="${escapeHtml(identity)}">${renderInline(raw, context)}</h${level}>`);
      index++;
      continue;
    }

    if (/^\s{0,3}((\*\s*){3,}|(-\s*){3,}|(_\s*){3,})$/.test(line)) {
      output.push("<hr>");
      index++;
      continue;
    }

    if (/^\s{0,3}>/.test(line)) {
      const quoteLines = [];

      while (index < lines.length && /^\s{0,3}>/.test(lines[index])) {
        quoteLines.push(lines[index].replace(/^\s{0,3}>\s?/, ""));
        index++;
      }

      output.push(`<blockquote>\n${renderBlocks(quoteLines, context)}\n</blockquote>`);
      continue;
    }

    if (line.includes("|") && index + 1 < lines.length && isTableSeparator(lines[index + 1])) {
      const header = splitTableRow(line);
      const separator = splitTableRow(lines[index + 1]);
      const alignments = separator.map((cell) => {
        const left = cell.startsWith(":");
        const right = cell.endsWith(":");
        return left && right ? "center" : right ? "right" : left ? "left" : null;
      });
      index += 2;
      const rows = [];

      while (index < lines.length && lines[index].trim() !== "" && lines[index].includes("|")) {
        rows.push(splitTableRow(lines[index]));
        index++;
      }

      const renderCell = (tag, content, column) => {
        const alignment = alignments[column];
        const className = alignment ? ` class="align-${alignment}"` : "";
        return `<${tag}${className}>${renderInline(content, context)}</${tag}>`;
      };
      let table = `<div class="table-wrap"><table>\n<thead><tr>${header
        .map((cell, column) => renderCell("th", cell, column))
        .join("")}</tr></thead>\n`;

      if (rows.length > 0) {
        table += `<tbody>\n${rows
          .map(
            (row) =>
              `<tr>${header
                .map((_, column) => renderCell("td", row[column] ?? "", column))
                .join("")}</tr>`,
          )
          .join("\n")}\n</tbody>\n`;
      }

      table += "</table></div>";
      output.push(table);
      continue;
    }

    if (/^(\s*)([-*+]|\d+[.)])\s+/.test(line)) {
      const list = renderList(lines, index, context);
      output.push(list.html);
      index = list.next;
      continue;
    }

    const paragraphLines = [];

    while (index < lines.length) {
      if (/^\s*$/.test(lines[index])) {
        break;
      }

      if (paragraphLines.length > 0 && startsBlock(lines, index)) {
        break;
      }

      paragraphLines.push(lines[index].trim());
      index++;
    }

    if (paragraphLines.length > 0) {
      output.push(`<p>${renderInline(paragraphLines.join("\n"), context)}</p>`);
    }
  }

  return output.join("\n");
}

function renderMarkdown(markdown, resolveLink) {
  const context = {
    resolveLink,
    headings: [],
    slugCounts: new Map(),
    uniqueId(base) {
      const normalized = base || "section";
      const count = this.slugCounts.get(normalized) ?? 0;
      this.slugCounts.set(normalized, count + 1);
      return count === 0 ? normalized : `${normalized}-${count}`;
    },
  };
  const html = renderBlocks(markdown.replace(/\r\n?/g, "\n").split("\n"), context);
  return { html, headings: context.headings };
}

function renderPageCards(pages) {
  const cards = pages
    .filter((page) => !page.isIndex)
    .map((page) => {
      const href = relativeLink("index.html", page.outputPath);
      const description = page.description
        ? `<span class="page-card-desc">${escapeHtml(page.description)}</span>`
        : "";

      return `<a class="page-card" href="${escapeHtml(href)}"><span class="page-card-title">${escapeHtml(page.label)}</span>${description}</a>`;
    })
    .join("\n");

  return `<div class="page-cards">\n${cards}\n</div>`;
}

function renderNavigation(pages, currentPage) {
  const groups = new Map();

  for (const page of pages) {
    if (!groups.has(page.group)) {
      groups.set(page.group, []);
    }

    groups.get(page.group).push(page);
  }

  return [...groups.entries()]
    .map(([group, items]) => {
      const links = items
        .map((page) => {
          const href = relativeLink(currentPage.outputPath, page.outputPath);
          const current = page === currentPage ? ' aria-current="page"' : "";
          return `<li><a href="${escapeHtml(href)}"${current}>${escapeHtml(page.label)}</a></li>`;
        })
        .join("\n");

      return `<div class="nav-group">\n<h2 class="nav-group-title">${escapeHtml(group)}</h2>\n<ul class="nav-links">\n${links}\n</ul>\n</div>`;
    })
    .join("\n");
}

function renderToc(headings) {
  if (headings.length === 0) {
    return "";
  }

  const links = headings
    .map(
      (heading) =>
        `<li><a class="toc-depth-${heading.level}" href="#${escapeHtml(heading.id)}">${escapeHtml(heading.text)}</a></li>`,
    )
    .join("\n");

  return `<div class="toc">\n<h2 class="toc-title">On this page</h2>\n<ul class="toc-links">\n${links}\n</ul>\n</div>`;
}

function renderPageHtml(page, pages, html, headings) {
  const prefix = assetsPrefix(page.outputPath);
  const homeHref = relativeLink(page.outputPath, "index.html");
  const navigation = renderNavigation(pages, page);
  const toc = renderToc(headings);
  const pageIndex = pages.indexOf(page);
  const previous = pageIndex > 0 ? pages[pageIndex - 1] : null;
  const next = pageIndex >= 0 && pageIndex + 1 < pages.length ? pages[pageIndex + 1] : null;
  const pageNav = [
    previous
      ? `<a class="page-nav-link page-nav-prev" href="${escapeHtml(relativeLink(page.outputPath, previous.outputPath))}"><span class="page-nav-label">Previous</span><span class="page-nav-title">${escapeHtml(previous.label)}</span></a>`
      : "",
    next
      ? `<a class="page-nav-link page-nav-next" href="${escapeHtml(relativeLink(page.outputPath, next.outputPath))}"><span class="page-nav-label">Next</span><span class="page-nav-title">${escapeHtml(next.label)}</span></a>`
      : "",
  ]
    .filter(Boolean)
    .join("\n");
  const description = page.description || `Respect.CommandLine documentation: ${page.title}`;
  const documentTitle = page.isIndex
    ? "Respect.CommandLine documentation"
    : `${page.title} · Respect.CommandLine`;

  return `<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<meta name="color-scheme" content="light dark">
<title>${escapeHtml(documentTitle)}</title>
<meta name="description" content="${escapeHtml(description)}">
<link rel="stylesheet" href="${prefix}assets/site.css">
<link rel="icon" href="${prefix}assets/favicon.svg" type="image/svg+xml">
<script>
(() => {
  try {
    const theme = localStorage.getItem("respect-docs-theme");
    if (theme === "light" || theme === "dark") {
      document.documentElement.dataset.theme = theme;
    }
  } catch {
  }
})();
</script>
<script src="${prefix}assets/site.js" defer></script>
</head>
<body>
<a class="skip-link" href="#main">Skip to content</a>
<header class="site-header">
  <a class="brand" href="${escapeHtml(homeHref)}">
    <span class="brand-mark" aria-hidden="true">R</span>
    <span>Respect.CommandLine <span class="brand-subtitle">Documentation</span></span>
  </a>
  <div class="header-actions">
    <a class="header-link" href="https://github.com/Hoxiee/Respect.CommandLine">GitHub</a>
    <button id="theme-toggle" class="theme-toggle" type="button" aria-label="Toggle color theme">Theme</button>
  </div>
</header>
<div class="site-layout">
  <aside class="sidebar" aria-label="Documentation navigation">
    <nav class="site-nav">
${navigation}
    </nav>
${toc}
  </aside>
  <main id="main" class="content">
    <article class="prose">
${html}
    </article>
${pageNav ? `    <nav class="page-nav" aria-label="Page navigation">\n${pageNav}\n    </nav>` : ""}
  </main>
</div>
<footer class="site-footer">
  <p><a href="https://github.com/Hoxiee/Respect.CommandLine">Respect.CommandLine</a> documentation · MIT License · Built from the repository's Markdown guides.</p>
</footer>
</body>
</html>
`;
}

function copyDirectory(sourceDir, destinationDir) {
  if (!fs.existsSync(sourceDir)) {
    return [];
  }

  const copied = [];

  for (const entry of fs.readdirSync(sourceDir, { withFileTypes: true })) {
    const sourcePath = path.join(sourceDir, entry.name);
    const destinationPath = path.join(destinationDir, entry.name);

    if (entry.isDirectory()) {
      fs.mkdirSync(destinationPath, { recursive: true });
      copied.push(...copyDirectory(sourcePath, destinationPath));
    } else if (entry.isFile()) {
      fs.mkdirSync(path.dirname(destinationPath), { recursive: true });
      fs.copyFileSync(sourcePath, destinationPath);
      copied.push(destinationPath);
    }
  }

  return copied;
}

function checkLinks(pages, htmlByPage) {
  const idMap = new Map();

  for (const [outputPath, html] of htmlByPage) {
    const ids = new Set();
    const pattern = /\bid="([^"]+)"/g;
    let match;

    while ((match = pattern.exec(html)) !== null) {
      ids.add(match[1]);
    }

    idMap.set(outputPath, ids);
  }

  const failures = [];
  let checked = 0;

  for (const page of pages) {
    const html = htmlByPage.get(page.outputPath);
    const pattern = /\b(?:href|src)="([^"]*)"/g;
    let match;

    while ((match = pattern.exec(html)) !== null) {
      const href = decodeHtmlEntities(match[1]);

      if (!href || /^(?:https?:|mailto:|tel:|data:|\/\/)/i.test(href)) {
        continue;
      }

      checked++;
      const hashIndex = href.indexOf("#");
      const rawPath = hashIndex === -1 ? href : href.slice(0, hashIndex);
      const fragment = hashIndex === -1 ? null : href.slice(hashIndex + 1);

      if (!rawPath) {
        if (fragment && !(idMap.get(page.outputPath)?.has(fragment) ?? false)) {
          failures.push(`${page.outputPath}: missing heading #${fragment}`);
        }

        continue;
      }

      let decodedPath = rawPath;

      try {
        decodedPath = decodeURIComponent(rawPath);
      } catch {
        decodedPath = rawPath;
      }

      const target = decodedPath.startsWith("/")
        ? path.posix.normalize(decodedPath.slice(1))
        : path.posix.normalize(path.posix.join(path.posix.dirname(page.outputPath), decodedPath));

      if (target.startsWith("..") || path.posix.isAbsolute(target)) {
        failures.push(`${page.outputPath}: link escapes site root: ${href}`);
        continue;
      }

      const targetFile = path.join(outDir, ...target.split("/"));

      if (!fs.existsSync(targetFile) || fs.statSync(targetFile).isDirectory()) {
        failures.push(`${page.outputPath}: missing link target ${href}`);
        continue;
      }

      if (fragment && target.endsWith(".html")) {
        if (!(idMap.get(target)?.has(fragment) ?? false)) {
          failures.push(`${page.outputPath}: missing anchor #${fragment} in ${target}`);
        }
      }
    }
  }

  return { checked, failures };
}

function main() {
  if (!fs.existsSync(indexSource)) {
    throw new Error(`Missing docs-site index: ${indexSource}`);
  }

  if (!fs.existsSync(docsDir)) {
    throw new Error(`Missing docs directory: ${docsDir}`);
  }

  const pages = readPageSources();
  const sourcePagesByRepoRel = new Map(pages.map((page) => [page.repoRel, page]));
  const outputSet = new Set(pages.map((page) => page.outputPath));
  const copiedAssets = new Map();

  const nonMarkdownDocs = walkFiles(docsDir).filter((fullPath) => !fullPath.endsWith(".md"));

  for (const fullPath of nonMarkdownDocs) {
    const relativeFromDocs = toPosix(path.relative(docsDir, fullPath));
    copiedAssets.set("docs/" + relativeFromDocs, relativeFromDocs);
  }

  fs.rmSync(outDir, { recursive: true, force: true });
  fs.mkdirSync(outDir, { recursive: true });
  fs.mkdirSync(path.join(outDir, "assets"), { recursive: true });

  const assetFiles = copyDirectory(assetsSourceDir, path.join(outDir, "assets"));

  for (const fullPath of nonMarkdownDocs) {
    const relativeFromDocs = toPosix(path.relative(docsDir, fullPath));
    const destination = path.join(outDir, ...relativeFromDocs.split("/"));
    fs.mkdirSync(path.dirname(destination), { recursive: true });
    fs.copyFileSync(fullPath, destination);
  }

  const htmlByPage = new Map();

  for (const page of pages) {
    let markdown = page.markdown;
    const resolveLink = createLinkResolver(page, sourcePagesByRepoRel, copiedAssets, outputSet);

    if (page.isIndex && markdown.includes("<!-- site:page-list -->")) {
      markdown = markdown.replace("<!-- site:page-list -->", "SITE_PAGE_LIST_PLACEHOLDER");
    }

    const rendered = renderMarkdown(markdown, resolveLink);
    let html = rendered.html;

    if (page.isIndex && html.includes("<p>SITE_PAGE_LIST_PLACEHOLDER</p>")) {
      html = html.replace("<p>SITE_PAGE_LIST_PLACEHOLDER</p>", renderPageCards(pages));
    }

    if (!html.trim()) {
      throw new Error(`Page rendered empty: ${page.repoRel}`);
    }

    const fullHtml = renderPageHtml(page, pages, html, rendered.headings);
    htmlByPage.set(page.outputPath, fullHtml);
    const destination = path.join(outDir, ...page.outputPath.split("/"));
    fs.mkdirSync(path.dirname(destination), { recursive: true });
    fs.writeFileSync(destination, fullHtml, "utf8");
  }

  const linkCheck = checkLinks(pages, htmlByPage);

  if (linkCheck.failures.length > 0) {
    console.error(`Broken internal links (${linkCheck.failures.length}):`);

    for (const failure of linkCheck.failures) {
      console.error(`  - ${failure}`);
    }

    process.exitCode = 1;
    return;
  }

  console.log(
    `Built ${pages.length} pages, ${assetFiles.length} site assets, and ${nonMarkdownDocs.length} copied docs assets into ${toPosix(path.relative(repoRoot, outDir))}.`,
  );
  console.log(`Checked ${linkCheck.checked} internal links and anchors.`);

  for (const page of pages) {
    console.log(`  ${page.outputPath.padEnd(42)} ${page.label}`);
  }
}

try {
  main();
} catch (error) {
  console.error(error instanceof Error ? error.stack ?? error.message : String(error));
  process.exitCode = 1;
}
