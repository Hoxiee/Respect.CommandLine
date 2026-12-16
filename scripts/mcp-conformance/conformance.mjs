#!/usr/bin/env node
// External MCP conformance checks for Respect.CommandLine.Mcp.
//
// The official TypeScript SDK is the primary client (legacy initialize handshake,
// currently negotiating 2025-11-25). The stateless 2026-07-28 revision is newer than
// the SDK's latest protocol revision, so its requests are driven directly over stdio
// with JSON-RPC 2.0 according to docs/mcp.md. CLI surfaces (`mcp describe`, `mcp config`)
// are checked as ordinary child processes.

import assert from "node:assert/strict";
import { spawn, spawnSync } from "node:child_process";
import { existsSync } from "node:fs";
import { mkdtemp, readFile, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StdioClientTransport } from "@modelcontextprotocol/sdk/client/stdio.js";
import { AjvJsonSchemaValidator } from "@modelcontextprotocol/sdk/validation/ajv";

const here = dirname(fileURLToPath(import.meta.url));
const repoRoot = resolve(here, "../..");

function findServer() {
  const explicitIndex = process.argv.indexOf("--server");
  const candidates = [];
  if (explicitIndex >= 0 && process.argv[explicitIndex + 1]) {
    candidates.push(process.argv[explicitIndex + 1]);
  }
  if (process.env.RESPECT_MCP_SERVER) {
    candidates.push(process.env.RESPECT_MCP_SERVER);
  }

  const configurations = ["Debug", "Release"];
  const frameworks = ["net10.0", "net8.0"];
  for (const configuration of configurations) {
    for (const framework of frameworks) {
      candidates.push(join(repoRoot, "samples", "Sample.Typed", "bin", configuration, framework, "Sample.Typed"));
    }
  }

  for (const candidate of candidates) {
    const absolute = resolve(candidate);
    if (existsSync(absolute)) {
      return absolute;
    }
  }

  throw new Error(
    "Sample.Typed server executable not found. Build samples/Sample.Typed or pass --server <path> / RESPECT_MCP_SERVER.");
}

const serverPath = findServer();
const MODERN_VERSION = "2026-07-28";

// ---------------------------------------------------------------------------
// Result helpers
// ---------------------------------------------------------------------------

function assertToolContentMatchesEnvelope(result, label = "tool result") {
  assert.ok(Array.isArray(result.content), `${label}: content must be an array`);
  assert.ok(result.content.length > 0, `${label}: content must not be empty`);
  const textBlocks = result.content.filter((block) => block.type === "text");
  assert.ok(textBlocks.length > 0, `${label}: expected at least one text content block`);
  const last = textBlocks[textBlocks.length - 1];
  const parsed = JSON.parse(last.text);
  assert.deepEqual(parsed, result.structuredContent, `${label}: trailing JSON text must equal structuredContent`);
}

function assertSuccessEnvelope(structured, expected) {
  const {
    message = "Hello, Ada!",
    times = 1,
    style = "plain",
    command = "greet",
    commandId = "sample.greet",
  } = expected ?? {};

  assert.equal(structured.contractVersion, 2);
  assert.equal(structured.command, command);
  assert.equal(structured.commandId, commandId);
  assert.equal(structured.status, "Success");
  assert.equal(structured.exitCode, 0);
  assert.deepEqual(structured.data, { message, times, style });
  assert.deepEqual(structured.nextCommands, []);
  assert.deepEqual(structured.diagnostics, []);
}

function assertErrorEnvelope(structured, { code, status = "UsageError", exitCode = 2, target } = {}) {
  assert.equal(structured.contractVersion, 2);
  assert.equal(structured.command, "greet");
  assert.equal(structured.commandId, "sample.greet");
  assert.equal(structured.status, status);
  assert.equal(structured.exitCode, exitCode);
  assert.equal(structured.data, null);
  assert.ok(Array.isArray(structured.diagnostics) && structured.diagnostics.length >= 1,
    "error envelope must carry at least one diagnostic");
  const diagnostic = structured.diagnostics.find((entry) => entry.code === code);
  assert.ok(diagnostic, `expected diagnostic ${code}, got ${JSON.stringify(structured.diagnostics)}`);
  assert.equal(diagnostic.severity, "Error");
  if (target !== undefined) {
    assert.equal(diagnostic.target, target);
  }
  return diagnostic;
}

// ---------------------------------------------------------------------------
// Official SDK client
// ---------------------------------------------------------------------------

async function withSdkClient(serverArgs, callback) {
  const transport = new StdioClientTransport({
    command: serverPath,
    args: serverArgs,
    stderr: "pipe",
  });
  let stderr = "";
  transport.stderr?.on("data", (chunk) => { stderr += chunk.toString(); });
  const client = new Client({ name: "respect-mcp-conformance", version: "1.0.0" });
  try {
    await client.connect(transport);
    return await callback(client);
  } catch (error) {
    if (stderr.trim().length > 0) {
      error.message += `\nserver stderr:\n${stderr}`;
    }
    throw error;
  } finally {
    await client.close().catch(() => {});
  }
}

// ---------------------------------------------------------------------------
// Raw JSON-RPC stdio client for the modern revision and wire-level checks
// ---------------------------------------------------------------------------

class RawClient {
  #proc;
  #buffer = "";
  #nextId = 1;
  #pending = new Map();
  #onServerRequest;

  constructor(serverArgs, { onServerRequest } = {}) {
    this.#onServerRequest = onServerRequest;
    this.#proc = spawn(serverPath, serverArgs, { stdio: ["pipe", "pipe", "pipe"] });
    this.stderr = "";
    this.notifications = [];
    this.#proc.stderr.on("data", (chunk) => { this.stderr += chunk.toString(); });
    this.#proc.stdout.setEncoding("utf8");
    this.#proc.stdout.on("data", (chunk) => this.#onData(chunk));
    this.#proc.stdin.on("error", () => {});
    this.exited = new Promise((resolveExit) => {
      this.#proc.on("close", (code, signal) => {
        for (const entry of this.#pending.values()) {
          clearTimeout(entry.timer);
          entry.reject(new Error(`server exited (code ${code}, signal ${signal}) before response; stderr:\n${this.stderr}`));
        }
        this.#pending.clear();
        resolveExit({ code, signal });
      });
    });
  }

  #onData(chunk) {
    this.#buffer += chunk;
    let newline;
    while ((newline = this.#buffer.indexOf("\n")) >= 0) {
      const line = this.#buffer.slice(0, newline);
      this.#buffer = this.#buffer.slice(newline + 1);
      if (line.trim().length === 0) {
        continue;
      }
      const message = JSON.parse(line);
      if (Object.hasOwn(message, "method")) {
        if (Object.hasOwn(message, "id")) {
          void this.#handleServerRequest(message);
        } else {
          this.notifications.push(message);
        }
      } else if (message.id !== undefined && message.id !== null) {
        const entry = this.#pending.get(message.id);
        if (entry) {
          this.#pending.delete(message.id);
          clearTimeout(entry.timer);
          entry.resolve(message);
        }
      }
    }
  }

  async #handleServerRequest(message) {
    if (!this.#onServerRequest) {
      this.send({ jsonrpc: "2.0", id: message.id, error: { code: -32601, message: "Client has no handler" } });
      return;
    }
    try {
      const result = await this.#onServerRequest(message);
      if (result !== undefined) {
        this.send({ jsonrpc: "2.0", id: message.id, result });
      }
    } catch (error) {
      this.send({ jsonrpc: "2.0", id: message.id, error: { code: -32603, message: String(error?.message ?? error) } });
    }
  }

  send(message) {
    this.#proc.stdin.write(JSON.stringify(message) + "\n");
  }

  request(method, params, timeoutMs = 15000) {
    const id = this.#nextId++;
    const message = { jsonrpc: "2.0", id, method };
    if (params !== undefined) {
      message.params = params;
    }
    return new Promise((resolveResponse, reject) => {
      const timer = setTimeout(() => {
        this.#pending.delete(id);
        reject(new Error(`timeout waiting for response to ${method} (id ${id}); stderr:\n${this.stderr}`));
      }, timeoutMs);
      this.#pending.set(id, { resolve: resolveResponse, reject, timer });
      this.send(message);
    });
  }

  async close() {
    this.#proc.stdin.end();
    const timeout = new Promise((resolveTimeout) => setTimeout(() => resolveTimeout({ timedOut: true }), 10000));
    const outcome = await Promise.race([this.exited, timeout]);
    if (outcome.timedOut) {
      this.#proc.kill("SIGKILL");
      await this.exited;
    }
  }
}

function expectResult(response) {
  if (response.error) {
    assert.fail(`expected JSON-RPC result, got error ${JSON.stringify(response.error)}`);
  }
  return response.result;
}

function expectError(response, code, pattern) {
  assert.ok(response.error, `expected JSON-RPC error, got ${JSON.stringify(response)}`);
  assert.equal(response.error.code, code, `unexpected error code in ${JSON.stringify(response.error)}`);
  if (pattern) {
    assert.match(response.error.message, pattern);
  }
  return response.error;
}

function modernMeta(capabilities = {}) {
  return {
    "io.modelcontextprotocol/protocolVersion": MODERN_VERSION,
    "io.modelcontextprotocol/clientCapabilities": capabilities,
  };
}

function modernParams(params = {}, capabilities = {}) {
  return { ...params, _meta: modernMeta(capabilities) };
}

const successArgs = { name: "Ada", times: 2, upper: true };
const successEnvelope = {
  message: "HELLO, Ada!",
  times: 2,
  style: "plain",
};

// ---------------------------------------------------------------------------
// Test registry
// ---------------------------------------------------------------------------

const tests = [];
function test(group, name, run) {
  tests.push({ group, name, run });
}

const tempRoot = await mkdtemp(join(tmpdir(), "respect-mcp-conformance-"));
process.on("exit", () => {
  // Best-effort synchronous cleanup of the audit directory; async cleanup runs below.
  spawnSync("rm", ["-rf", tempRoot], { stdio: "ignore" });
});

// ---------------------------------------------------------------------------
// Official SDK: legacy 2025-11-25 initialize and discovery
// ---------------------------------------------------------------------------

test("official-sdk (2025-11-25)", "initialize handshake negotiates legacy protocol", async () => {
  await withSdkClient(["mcp", "serve"], async (client) => {
    const serverVersion = client.getServerVersion();
    assert.equal(serverVersion.name, "typed");
    assert.equal(serverVersion.version, "1.0.0");
    assert.equal(serverVersion.title, "typed");

    const capabilities = client.getServerCapabilities();
    assert.ok(capabilities && typeof capabilities === "object");
    assert.equal(typeof capabilities.tools, "object");
    assert.equal(typeof capabilities.resources, "object");

    const instructions = client.getInstructions();
    assert.equal(typeof instructions, "string");
    assert.match(instructions, /structuredContent/);

    await client.ping();
  });
});

test("official-sdk (2025-11-25)", "tools/list exposes stable id, schemas, annotations", async () => {
  await withSdkClient(["mcp", "serve"], async (client) => {
    const { tools } = await client.listTools();
    assert.equal(tools.length, 1);
    const tool = tools[0];
    assert.equal(tool.name, "sample.greet");
    assert.equal(tool.title, "typed greet");
    assert.equal(tool.description, "Greet someone.");
    assert.equal(tool.inputSchema.type, "object");
    assert.deepEqual(tool.inputSchema.required, ["name"]);
    assert.equal(tool.inputSchema.additionalProperties, false);
    assert.deepEqual(Object.keys(tool.inputSchema.properties).sort(),
      ["name", "passthrough", "style", "times", "upper"]);
    assert.equal(tool.inputSchema.properties.times.type, "integer");
    assert.equal(tool.inputSchema.properties.times.format, "int32");
    assert.equal(tool.inputSchema.properties.times.minimum, -2147483648);
    assert.equal(tool.inputSchema.properties.times.maximum, 2147483647);
    assert.equal(tool.inputSchema.properties.times.default, 1);
    assert.deepEqual(tool.inputSchema.properties.style.enum, ["plain", "jsonl"]);
    assert.equal(tool.inputSchema.properties.style.default, "plain");
    assert.equal(tool.inputSchema.properties.passthrough.type, "array");
    assert.equal(tool.inputSchema.properties.passthrough.items.type, "string");

    assert.equal(tool.outputSchema.type, "object");
    assert.ok(tool.outputSchema.required.includes("contractVersion"));
    assert.ok(tool.outputSchema.required.includes("data"));
    assert.equal(tool.outputSchema.properties.contractVersion.type, "integer");
    assert.deepEqual(tool.outputSchema.properties.data, {});
    assert.deepEqual(tool.outputSchema.if, {
      properties: { status: { const: "Success" } },
      required: ["status"],
    });
    assert.deepEqual(tool.outputSchema.then, {
      properties: {
        data: {
          type: "object",
          properties: {
            message: { type: "string" },
            times: { type: "integer", format: "int32" },
            style: { type: "string" },
          },
          required: ["message", "times"],
        },
      },
    });

    // Compile the advertised schema with the official SDK's validator: Success must carry the
    // typed payload, while failure statuses accept null or arbitrary partial data.
    const validateOutput = new AjvJsonSchemaValidator().getValidator(tool.outputSchema);
    const successEnvelope = {
      contractVersion: 2,
      command: "greet",
      commandId: "sample.greet",
      status: "Success",
      exitCode: 0,
      data: { message: "Hello, Ada!", times: 1, style: "plain" },
      nextCommands: [],
      diagnostics: [],
    };
    assert.equal(validateOutput(successEnvelope).valid, true);
    assert.equal(validateOutput({ ...successEnvelope, data: null }).valid, false);
    assert.equal(validateOutput({ ...successEnvelope, data: { message: "partial" } }).valid, false);
    assert.equal(validateOutput({ ...successEnvelope, data: { message: 1, times: "one" } }).valid, false);

    const failureEnvelope = {
      ...successEnvelope,
      status: "UsageError",
      exitCode: 2,
      data: null,
      diagnostics: [{ code: "RCL1002", severity: "Error", message: "Unknown argument 'bogus'." }],
    };
    assert.equal(validateOutput(failureEnvelope).valid, true);
    assert.equal(validateOutput({ ...failureEnvelope, status: "Failure", exitCode: 1 }).valid, true);
    assert.equal(
      validateOutput({
        ...failureEnvelope,
        status: "Failure",
        exitCode: 1,
        data: { message: "partial failure data", extra: true },
      }).valid,
      true);
    assert.equal(
      validateOutput({ ...successEnvelope, data: { message: "partial failure data", extra: true } }).valid,
      false);

    assert.equal(tool.annotations.readOnlyHint, false);
  });
});

test("official-sdk (2025-11-25)", "tools/call returns structuredContent and matching JSON text", async () => {
  await withSdkClient(["mcp", "serve"], async (client) => {
    const result = await client.callTool({ name: "sample.greet", arguments: successArgs });
    assert.equal(result.isError, false);
    assertSuccessEnvelope(result.structuredContent, successEnvelope);

    assert.equal(result.content.length, 2);
    assert.equal(result.content[0].type, "text");
    assert.equal(result.content[0].text, "HELLO, Ada!\nHELLO, Ada!");
    assertToolContentMatchesEnvelope(result, "successful call");
  });
});

test("official-sdk (2025-11-25)", "tools/call honours enum, defaults, and passthrough array", async () => {
  await withSdkClient(["mcp", "serve"], async (client) => {
    const result = await client.callTool({
      name: "sample.greet",
      arguments: { name: "Bob", style: "jsonl", passthrough: ["--unmatched", "value"] },
    });
    assert.equal(result.isError, false);
    assertSuccessEnvelope(result.structuredContent, {
      message: "Hello, Bob!",
      times: 1,
      style: "jsonl",
    });
    assert.equal(result.content[0].text, "{\"message\":\"Hello, Bob!\"}");
    assertToolContentMatchesEnvelope(result, "jsonl call");
  });
});

test("official-sdk (2025-11-25)", "invalid arguments produce isError envelopes with RCL diagnostics", async () => {
  await withSdkClient(["mcp", "serve"], async (client) => {
    // Real clients call tools/list before tools/call; the official SDK caches the advertised
    // output schema, so every error envelope is validated against the nullable data union here.
    const { tools } = await client.listTools();
    assert.equal(tools.length, 1);

    const unknown = await client.callTool({
      name: "sample.greet",
      arguments: { name: "Ada", bogus: 1 },
    });
    assert.equal(unknown.isError, true);
    const unknownDiagnostic = assertErrorEnvelope(unknown.structuredContent, { code: "RCL1002", target: "bogus" });
    assert.match(unknownDiagnostic.message, /Unknown argument 'bogus'/);
    assert.match(unknown.content[0].text, /RCL1002/);
    assertToolContentMatchesEnvelope(unknown, "unknown argument error");

    const missing = await client.callTool({
      name: "sample.greet",
      arguments: {},
    });
    assert.equal(missing.isError, true);
    assertErrorEnvelope(missing.structuredContent, { code: "RCL1008", target: "name" });
    assertToolContentMatchesEnvelope(missing, "missing argument error");

    const wrongType = await client.callTool({
      name: "sample.greet",
      arguments: { name: "Ada", times: "two" },
    });
    assert.equal(wrongType.isError, true);
    assertErrorEnvelope(wrongType.structuredContent, { code: "RCL1006", target: "times" });
    assertToolContentMatchesEnvelope(wrongType, "wrong type error");
  });
});

test("official-sdk (2025-11-25)", "unknown tool is a JSON-RPC protocol error", async () => {
  await withSdkClient(["mcp", "serve"], async (client) => {
    await assert.rejects(
      () => client.callTool({ name: "nope", arguments: {} }),
      (error) => {
        assert.equal(error.code, -32602);
        assert.match(error.message, /Unknown tool: nope/);
        return true;
      });
  });
});

test("official-sdk (2025-11-25)", "resources list, templates, and reads expose catalog and schema", async () => {
  await withSdkClient(["mcp", "serve"], async (client) => {
    const resources = await client.listResources();
    assert.deepEqual(resources.resources.map((resource) => resource.uri),
      ["respect://commands", "respect://schema/output"]);
    const commandsResource = resources.resources.find((resource) => resource.uri === "respect://commands");
    assert.equal(commandsResource.mimeType, "application/json");
    assert.equal(commandsResource.name, "commands");
    const schemaResource = resources.resources.find((resource) => resource.uri === "respect://schema/output");
    assert.equal(schemaResource.mimeType, "application/schema+json");

    const templates = await client.listResourceTemplates();
    assert.equal(templates.resourceTemplates.length, 1);
    assert.equal(templates.resourceTemplates[0].uriTemplate, "respect://commands/{id}");
    assert.equal(templates.resourceTemplates[0].mimeType, "application/json");

    const catalog = await client.readResource({ uri: "respect://commands" });
    assert.equal(catalog.contents[0].uri, "respect://commands");
    assert.equal(catalog.contents[0].mimeType, "application/json");
    const catalogJson = JSON.parse(catalog.contents[0].text);
    assert.equal(catalogJson.contractVersion, 1);
    assert.equal(catalogJson.server, "typed");
    assert.equal(catalogJson.commands.length, 1);
    assert.equal(catalogJson.commands[0].id, "sample.greet");
    assert.deepEqual(catalogJson.commands[0].path, ["greet"]);
    assert.equal(catalogJson.commands[0].sourceId, "typed");
    assert.equal(catalogJson.commands[0].descriptor.id, "sample.greet");

    const schema = await client.readResource({ uri: "respect://schema/output" });
    assert.equal(schema.contents[0].mimeType, "application/schema+json");
    const schemaJson = JSON.parse(schema.contents[0].text);
    assert.equal(schemaJson.type, "object");
    assert.ok(schemaJson.required.includes("contractVersion"));
    assert.ok(schemaJson.required.includes("data"));
    assert.ok(schemaJson.properties.data);

    const single = await client.readResource({ uri: "respect://commands/sample.greet" });
    const singleJson = JSON.parse(single.contents[0].text);
    assert.equal(singleJson.contractVersion, 1);
    assert.equal(singleJson.id, "sample.greet");
    assert.equal(singleJson.descriptor.id, "sample.greet");
  });
});

test("official-sdk (2025-11-25)", "unknown resource returns legacy -32002", async () => {
  await withSdkClient(["mcp", "serve"], async (client) => {
    await assert.rejects(
      () => client.readResource({ uri: "respect://missing" }),
      (error) => {
        assert.equal(error.code, -32002);
        assert.match(error.message, /Resource not found: respect:\/\/missing/);
        return true;
      });
  });
});

// ---------------------------------------------------------------------------
// Official SDK: security and runtime flags
// ---------------------------------------------------------------------------

test("official-sdk security", "--deny hides the tool and refuses calls with RCL4001", async () => {
  await withSdkClient(["mcp", "serve", "--deny", "sample.greet"], async (client) => {
    const { tools } = await client.listTools();
    assert.deepEqual(tools, []);

    const result = await client.callTool({
      name: "sample.greet",
      arguments: { name: "Ada" },
    });
    assert.equal(result.isError, true);
    assertErrorEnvelope(result.structuredContent, { code: "RCL4001", status: "Failure", exitCode: 1 });
    assert.match(result.content[0].text, /RCL4001/);
  });
});

test("official-sdk security", "--read-only hides non-read-only tools and refuses calls", async () => {
  await withSdkClient(["mcp", "serve", "--read-only"], async (client) => {
    const { tools } = await client.listTools();
    assert.deepEqual(tools, []);

    const result = await client.callTool({
      name: "sample.greet",
      arguments: { name: "Ada" },
    });
    assert.equal(result.isError, true);
    assertErrorEnvelope(result.structuredContent, { code: "RCL4001", status: "Failure", exitCode: 1 });
  });
});

test("official-sdk security", "--allow sample.* exposes and permits the matched tool", async () => {
  await withSdkClient(["mcp", "serve", "--allow", "sample.*"], async (client) => {
    const { tools } = await client.listTools();
    assert.deepEqual(tools.map((tool) => tool.name), ["sample.greet"]);
    const result = await client.callTool({ name: "sample.greet", arguments: { name: "Ada" } });
    assert.equal(result.isError, false);
    assertSuccessEnvelope(result.structuredContent);
  });
});

test("official-sdk security", "--confirm all fails closed with RCL4002 without elicitation", async () => {
  await withSdkClient(["mcp", "serve", "--confirm", "all"], async (client) => {
    const { tools } = await client.listTools();
    assert.equal(tools.length, 1);

    const result = await client.callTool({
      name: "sample.greet",
      arguments: { name: "Ada" },
    });
    assert.equal(result.isError, true);
    const diagnostic = assertErrorEnvelope(result.structuredContent, {
      code: "RCL4002",
      status: "Failure",
      exitCode: 1,
    });
    assert.match(diagnostic.message, /elicitation|confirmation/i);
    assert.match(result.content[0].text, /remedy:/);
  });
});

// ---------------------------------------------------------------------------
// Wire-level legacy revision matrix and runtime audit
// ---------------------------------------------------------------------------

test("raw legacy wire", "initialize negotiates requested revisions and feature gates", async () => {
  for (const version of ["2024-11-05", "2025-03-26", "2025-06-18"]) {
    const client = new RawClient(["mcp", "serve"]);
    try {
      const init = expectResult(await client.request("initialize", {
        protocolVersion: version,
        capabilities: {},
        clientInfo: { name: "raw-conformance", version: "1.0.0" },
      }));
      assert.equal(init.protocolVersion, version);
      assert.equal(init.serverInfo.name, "typed");
      assert.equal(typeof init.capabilities.tools, "object");

      const list = expectResult(await client.request("tools/list", {}));
      const tool = list.tools[0];
      assert.equal(tool.name, "sample.greet");

      const call = expectResult(await client.request("tools/call", {
        name: "sample.greet",
        arguments: { name: "Ada" },
      }));
      assert.equal(call.isError, false);

      if (version === "2024-11-05") {
        assert.deepEqual(Object.keys(tool).sort(), ["description", "inputSchema", "name"]);
        assert.equal(call.structuredContent, undefined);
        assert.equal(call.content[0].text, "Hello, Ada!");
      } else if (version === "2025-03-26") {
        assert.deepEqual(Object.keys(tool).sort(), ["annotations", "description", "inputSchema", "name"]);
        assert.equal(call.structuredContent, undefined);
      } else {
        assert.ok(tool.title);
        assert.ok(tool.outputSchema);
        assert.ok(tool.annotations);
        assertSuccessEnvelope(call.structuredContent);
      }
    } finally {
      await client.close();
    }
  }
});

test("raw legacy wire", "unknown initialize version negotiates 2025-11-25", async () => {
  const client = new RawClient(["mcp", "serve"]);
  try {
    const init = expectResult(await client.request("initialize", {
      protocolVersion: "2099-01-01",
      capabilities: {},
      clientInfo: { name: "raw-conformance", version: "1.0.0" },
    }));
    assert.equal(init.protocolVersion, "2025-11-25");
    const list = expectResult(await client.request("tools/list", {}));
    assert.equal(list.tools[0].name, "sample.greet");
  } finally {
    await client.close();
  }
});

test("raw legacy wire", "elicitation confirmation round-trip, decline, and fail-closed", async () => {
  const requests = [];
  let responseMode = "accept";
  const client = new RawClient(["mcp", "serve", "--confirm", "all"], {
    onServerRequest: async (message) => {
      requests.push(message);
      assert.equal(message.method, "elicitation/create");
      assert.equal(message.params.mode, "form");
      assert.equal(message.params.requestedSchema.properties.confirm.type, "boolean");
      if (responseMode === "accept") {
        return { action: "accept", content: { confirm: true } };
      }
      return { action: "decline" };
    },
  });
  try {
    const init = expectResult(await client.request("initialize", {
      protocolVersion: "2025-11-25",
      capabilities: { elicitation: {} },
      clientInfo: { name: "raw-conformance", version: "1.0.0" },
    }));
    assert.equal(init.protocolVersion, "2025-11-25");

    const accepted = expectResult(await client.request("tools/call", {
      name: "sample.greet",
      arguments: { name: "Ada" },
    }));
    assert.equal(accepted.isError, false);
    assertSuccessEnvelope(accepted.structuredContent);
    assert.equal(requests.length, 1);

    responseMode = "decline";
    const declined = expectResult(await client.request("tools/call", {
      name: "sample.greet",
      arguments: { name: "Ada" },
    }));
    assert.equal(declined.isError, true);
    assertErrorEnvelope(declined.structuredContent, { code: "RCL4003", status: "Failure", exitCode: 1 });
    assert.equal(requests.length, 2);
  } finally {
    await client.close();
  }

  const noElicitation = new RawClient(["mcp", "serve", "--confirm", "all"]);
  try {
    expectResult(await noElicitation.request("initialize", {
      protocolVersion: "2025-11-25",
      capabilities: {},
      clientInfo: { name: "raw-conformance", version: "1.0.0" },
    }));
    const refused = expectResult(await noElicitation.request("tools/call", {
      name: "sample.greet",
      arguments: { name: "Ada" },
    }));
    assert.equal(refused.isError, true);
    assertErrorEnvelope(refused.structuredContent, { code: "RCL4002", status: "Failure", exitCode: 1 });
  } finally {
    await noElicitation.close();
  }
});

test("raw legacy wire", "--audit writes JSON Lines events for calls and resource reads", async () => {
  const auditPath = join(tempRoot, "audit.jsonl");
  const client = new RawClient(["mcp", "serve", "--audit", auditPath]);
  try {
    expectResult(await client.request("initialize", {
      protocolVersion: "2025-11-25",
      capabilities: {},
      clientInfo: { name: "raw-conformance", version: "1.0.0" },
    }));
    const success = expectResult(await client.request("tools/call", {
      name: "sample.greet",
      arguments: { name: "Ada" },
    }));
    assert.equal(success.isError, false);

    const invalid = expectResult(await client.request("tools/call", {
      name: "sample.greet",
      arguments: { name: "Ada", bogus: 1 },
    }));
    assert.equal(invalid.isError, true);

    const resource = expectResult(await client.request("resources/read", { uri: "respect://commands" }));
    assert.equal(resource.contents[0].uri, "respect://commands");
  } finally {
    await client.close();
  }

  const raw = await readFile(auditPath, "utf8");
  const events = raw.trim().split("\n").map((line) => JSON.parse(line));
  assert.ok(events.length >= 3);
  for (const event of events) {
    assert.equal(typeof event.timestamp, "string");
    assert.equal(typeof event.kind, "string");
  }
  const kinds = new Set(events.map((event) => event.kind));
  assert.ok(kinds.has("ToolCallCompleted"));
  assert.ok(kinds.has("ToolCallFailed"));
  assert.ok(kinds.has("ResourceRead"));
  const completed = events.find((event) => event.kind === "ToolCallCompleted");
  assert.equal(completed.toolName, "sample.greet");
  assert.deepEqual(completed.arguments, { name: "Ada" });
  assert.equal(completed.success, true);
});

// ---------------------------------------------------------------------------
// Raw modern revision 2026-07-28
// ---------------------------------------------------------------------------

test("raw modern (2026-07-28)", "server/discover advertises protocol, capabilities, and serverInfo", async () => {
  const client = new RawClient(["mcp", "serve"]);
  try {
    const result = expectResult(await client.request("server/discover", { _meta: modernMeta() }));
    assert.equal(result.resultType, "complete");
    assert.deepEqual(result.supportedVersions, [MODERN_VERSION]);
    assert.equal(typeof result.capabilities.tools, "object");
    assert.equal(typeof result.capabilities.resources, "object");
    assert.equal(result.ttlMs, 0);
    assert.equal(result.cacheScope, "public");
    assert.equal(typeof result.instructions, "string");
    assert.equal(result._meta["io.modelcontextprotocol/serverInfo"].name, "typed");
    assert.equal(result._meta["io.modelcontextprotocol/serverInfo"].version, "1.0.0");
    assert.equal(result._meta["io.modelcontextprotocol/serverInfo"].title, "typed");
  } finally {
    await client.close();
  }
});

test("raw modern (2026-07-28)", "metadata validation and error contracts", async () => {
  const client = new RawClient(["mcp", "serve"]);
  try {
    const missingMeta = await client.request("server/discover", {});
    expectError(missingMeta, -32602, /_meta/);

    const missingCapabilities = await client.request("tools/list", {
      _meta: { "io.modelcontextprotocol/protocolVersion": MODERN_VERSION },
    });
    expectError(missingCapabilities, -32602, /clientCapabilities/);

    const unsupported = await client.request("tools/list", {
      _meta: {
        "io.modelcontextprotocol/protocolVersion": "2025-11-25",
        "io.modelcontextprotocol/clientCapabilities": {},
      },
    });
    const unsupportedError = expectError(unsupported, -32022, /Unsupported protocol version/);
    assert.deepEqual(unsupportedError.data, { supported: [MODERN_VERSION], requested: "2025-11-25" });

    const ping = await client.request("ping", { _meta: modernMeta() });
    expectError(ping, -32601, /Method not found: ping/);

    const cursor = await client.request("tools/list", {
      cursor: "next",
      _meta: modernMeta(),
    });
    expectError(cursor, -32602, /cursor/i);

    const unknownResource = await client.request("resources/read", modernParams({ uri: "respect://missing" }));
    expectError(unknownResource, -32602, /Resource not found/);
  } finally {
    await client.close();
  }
});

test("raw modern (2026-07-28)", "tools/list and tools/call carry resultType, caching, and envelopes", async () => {
  const client = new RawClient(["mcp", "serve"]);
  try {
    const list = expectResult(await client.request("tools/list", modernParams()));
    assert.equal(list.resultType, "complete");
    assert.equal(list.ttlMs, 0);
    assert.equal(list.cacheScope, "public");
    assert.equal(list._meta["io.modelcontextprotocol/serverInfo"].name, "typed");
    assert.equal(list.tools.length, 1);
    assert.equal(list.tools[0].name, "sample.greet");
    assert.ok(list.tools[0].outputSchema);

    const call = expectResult(await client.request("tools/call", modernParams({
      name: "sample.greet",
      arguments: successArgs,
    })));
    assert.equal(call.resultType, "complete");
    assert.equal(call.isError, false);
    assert.equal(call._meta["io.modelcontextprotocol/serverInfo"].name, "typed");
    assertSuccessEnvelope(call.structuredContent, successEnvelope);
    assertToolContentMatchesEnvelope(call, "modern success");

    const invalid = expectResult(await client.request("tools/call", modernParams({
      name: "sample.greet",
      arguments: { name: "Ada", bogus: 1 },
    })));
    assert.equal(invalid.resultType, "complete");
    assert.equal(invalid.isError, true);
    assertErrorEnvelope(invalid.structuredContent, { code: "RCL1002", target: "bogus" });
    assertToolContentMatchesEnvelope(invalid, "modern error");

    const missing = expectResult(await client.request("tools/call", modernParams({
      name: "sample.greet",
      arguments: {},
    })));
    assert.equal(missing.isError, true);
    assertErrorEnvelope(missing.structuredContent, { code: "RCL1008", target: "name" });

    const unknownTool = await client.request("tools/call", modernParams({
      name: "nope",
      arguments: {},
    }));
    expectError(unknownTool, -32602, /Unknown tool: nope/);
  } finally {
    await client.close();
  }
});

test("raw modern (2026-07-28)", "resources list, templates, and reads include caching and result metadata", async () => {
  const client = new RawClient(["mcp", "serve"]);
  try {
    const list = expectResult(await client.request("resources/list", modernParams()));
    assert.equal(list.resultType, "complete");
    assert.equal(list.ttlMs, 0);
    assert.equal(list.cacheScope, "public");
    assert.equal(list._meta["io.modelcontextprotocol/serverInfo"].name, "typed");
    assert.deepEqual(list.resources.map((resource) => resource.uri),
      ["respect://commands", "respect://schema/output"]);

    const templates = expectResult(await client.request("resources/templates/list", modernParams()));
    assert.equal(templates.resultType, "complete");
    assert.equal(templates.ttlMs, 0);
    assert.equal(templates.cacheScope, "public");
    assert.equal(templates.resourceTemplates[0].uriTemplate, "respect://commands/{id}");

    const read = expectResult(await client.request("resources/read", modernParams({ uri: "respect://commands" })));
    assert.equal(read.resultType, "complete");
    assert.equal(read.ttlMs, 0);
    assert.equal(read.cacheScope, "public");
    assert.equal(read._meta["io.modelcontextprotocol/serverInfo"].name, "typed");
    const catalog = JSON.parse(read.contents[0].text);
    assert.equal(catalog.contractVersion, 1);
    assert.equal(catalog.commands[0].id, "sample.greet");
  } finally {
    await client.close();
  }
});

test("raw modern (2026-07-28)", "confirmation returns input_required, retries once, and rejects reuse", async () => {
  const client = new RawClient(["mcp", "serve", "--confirm", "all"]);
  try {
    const noElicitation = expectResult(await client.request("tools/call", modernParams({
      name: "sample.greet",
      arguments: { name: "Ada" },
    })));
    assert.equal(noElicitation.isError, true);
    assertErrorEnvelope(noElicitation.structuredContent, { code: "RCL4002", status: "Failure", exitCode: 1 });

    const first = expectResult(await client.request("tools/call", modernParams({
      name: "sample.greet",
      arguments: { name: "Ada" },
    }, { elicitation: {} })));
    assert.equal(first.resultType, "input_required");
    const confirmRequest = first.inputRequests.confirm;
    assert.equal(confirmRequest.method, "elicitation/create");
    assert.equal(confirmRequest.params.mode, "form");
    assert.equal(confirmRequest.params.requestedSchema.properties.confirm.type, "boolean");
    assert.equal(typeof first.requestState, "string");
    assert.ok(first.requestState.length > 0);
    assert.equal(first._meta["io.modelcontextprotocol/serverInfo"].name, "typed");

    const retryParams = modernParams({
      name: "sample.greet",
      arguments: { name: "Ada" },
      requestState: first.requestState,
      inputResponses: { confirm: { action: "accept", content: { confirm: true } } },
    }, { elicitation: {} });
    const retried = expectResult(await client.request("tools/call", retryParams));
    assert.equal(retried.resultType, "complete");
    assert.equal(retried.isError, false);
    assertSuccessEnvelope(retried.structuredContent);

    const reused = expectResult(await client.request("tools/call", retryParams));
    assert.equal(reused.resultType, "complete");
    assert.equal(reused.isError, true);
    assertErrorEnvelope(reused.structuredContent, { code: "RCL4003", status: "Failure", exitCode: 1 });

    const second = expectResult(await client.request("tools/call", modernParams({
      name: "sample.greet",
      arguments: { name: "Ada" },
    }, { elicitation: {} })));
    assert.equal(second.resultType, "input_required");
    const declined = expectResult(await client.request("tools/call", modernParams({
      name: "sample.greet",
      arguments: { name: "Ada" },
      requestState: second.requestState,
      inputResponses: { confirm: { action: "decline" } },
    }, { elicitation: {} })));
    assert.equal(declined.isError, true);
    assertErrorEnvelope(declined.structuredContent, { code: "RCL4003", status: "Failure", exitCode: 1 });

    const tampered = expectResult(await client.request("tools/call", modernParams({
      name: "sample.greet",
      arguments: { name: "Ada" },
      requestState: second.requestState + "tampered",
      inputResponses: { confirm: { action: "accept", content: { confirm: true } } },
    }, { elicitation: {} })));
    assert.equal(tampered.isError, true);
    assertErrorEnvelope(tampered.structuredContent, { code: "RCL4003", status: "Failure", exitCode: 1 });
  } finally {
    await client.close();
  }
});

test("raw modern (2026-07-28)", "--deny hides tools and refuses calls with RCL4001", async () => {
  const client = new RawClient(["mcp", "serve", "--deny", "sample.greet"]);
  try {
    const list = expectResult(await client.request("tools/list", modernParams()));
    assert.deepEqual(list.tools, []);
    const call = expectResult(await client.request("tools/call", modernParams({
      name: "sample.greet",
      arguments: { name: "Ada" },
    })));
    assert.equal(call.isError, true);
    assertErrorEnvelope(call.structuredContent, { code: "RCL4001", status: "Failure", exitCode: 1 });
  } finally {
    await client.close();
  }
});

// ---------------------------------------------------------------------------
// CLI surfaces: describe, config
// ---------------------------------------------------------------------------

function runCli(args) {
  const result = spawnSync(serverPath, args, { encoding: "utf8" });
  assert.equal(result.error, undefined, `failed to run CLI: ${result.error}`);
  assert.equal(result.status, 0, `CLI exited ${result.status}: ${result.stderr}`);
  return result.stdout;
}

test("cli", "mcp describe prints the projected manifest", async () => {
  const manifest = JSON.parse(runCli(["mcp", "describe"]));
  assert.equal(manifest.server.name, "typed");
  assert.equal(manifest.server.version, "1.0.0");
  assert.deepEqual(manifest.protocolVersions, [MODERN_VERSION]);
  assert.deepEqual(manifest.legacyProtocolVersions, ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"]);
  assert.equal(manifest.tools.length, 1);
  assert.equal(manifest.tools[0].name, "sample.greet");
  assert.deepEqual(manifest.resources.map((resource) => resource.uri),
    ["respect://commands", "respect://schema/output"]);
  assert.equal(manifest.resourceTemplates[0].uriTemplate, "respect://commands/{id}");
});

test("cli", "mcp config emits Claude/Cursor and VS Code client shapes", async () => {
  const claude = JSON.parse(runCli(["mcp", "config", "--client", "claude", "--command", "/opt/typed"]));
  assert.deepEqual(claude, {
    mcpServers: {
      typed: {
        command: "/opt/typed",
        args: ["mcp", "serve"],
      },
    },
  });

  const cursor = JSON.parse(runCli(["mcp", "config", "--client", "cursor", "--name", "acme", "--command", "/opt/typed"]));
  assert.deepEqual(cursor, {
    mcpServers: {
      acme: {
        command: "/opt/typed",
        args: ["mcp", "serve"],
      },
    },
  });

  const vscode = JSON.parse(runCli(["mcp", "config", "--client", "vscode", "--command", "/opt/typed"]));
  assert.deepEqual(vscode, {
    servers: {
      typed: {
        type: "stdio",
        command: "/opt/typed",
        args: ["mcp", "serve"],
      },
    },
  });
});

// ---------------------------------------------------------------------------
// Run
// ---------------------------------------------------------------------------

let passed = 0;
let failed = 0;
let currentGroup = null;

console.log(`Respect.CommandLine MCP conformance`);
console.log(`server: ${serverPath}`);
console.log(`official SDK: @modelcontextprotocol/sdk 1.32.2 (legacy protocol 2025-11-25)`);
console.log(`modern protocol checked at wire level: ${MODERN_VERSION}`);
console.log("");

try {
  for (const entry of tests) {
    if (entry.group !== currentGroup) {
      currentGroup = entry.group;
      console.log(`[${currentGroup}]`);
    }
    try {
      await entry.run();
      passed += 1;
      console.log(`  PASS  ${entry.name}`);
    } catch (error) {
      failed += 1;
      console.log(`  FAIL  ${entry.name}`);
      console.log(`        ${(error?.stack ?? String(error)).split("\n").join("\n        ")}`);
    }
  }
} finally {
  await rm(tempRoot, { recursive: true, force: true }).catch(() => {});
}

console.log("");
console.log(`Summary: ${passed} passed, ${failed} failed.`);

if (failed > 0) {
  process.exitCode = 1;
}
