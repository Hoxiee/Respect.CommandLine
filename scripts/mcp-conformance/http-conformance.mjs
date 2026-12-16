#!/usr/bin/env node
// External Streamable HTTP conformance checks for Respect.CommandLine.Mcp.AspNetCore.
//
// Drives samples/Sample.McpHttp with the official TypeScript SDK's
// StreamableHTTPClientTransport (legacy initialize handshake, negotiated 2025-11-25) and
// exercises the modern 2026-07-28 stateless revision and HTTP security behavior at the wire level.

import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { existsSync } from "node:fs";
import http from "node:http";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StreamableHTTPClientTransport } from "@modelcontextprotocol/sdk/client/streamableHttp.js";
import { AjvJsonSchemaValidator } from "@modelcontextprotocol/sdk/validation/ajv";

const here = dirname(fileURLToPath(import.meta.url));
const repoRoot = resolve(here, "../..");
const MODERN_VERSION = "2026-07-28";

function findServer() {
  const explicitIndex = process.argv.indexOf("--server");
  const candidates = [];
  if (explicitIndex >= 0 && process.argv[explicitIndex + 1]) {
    candidates.push(process.argv[explicitIndex + 1]);
  }
  if (process.env.RESPECT_MCP_HTTP_SERVER) {
    candidates.push(process.env.RESPECT_MCP_HTTP_SERVER);
  }

  for (const configuration of ["Debug", "Release"]) {
    for (const framework of ["net10.0", "net8.0"]) {
      candidates.push(join(
        repoRoot,
        "samples",
        "Sample.McpHttp",
        "bin",
        configuration,
        framework,
        "Sample.McpHttp",
      ));
    }
  }

  for (const candidate of candidates) {
    const absolute = resolve(candidate);
    if (existsSync(absolute)) {
      return absolute;
    }
  }

  throw new Error(
    "Sample.McpHttp server executable not found. Build samples/Sample.McpHttp or pass --server <path> / RESPECT_MCP_HTTP_SERVER.");
}

const serverPath = findServer();

function startServer() {
  const child = spawn(serverPath, [], { stdio: ["ignore", "pipe", "pipe"] });
  let stdout = "";
  let stderr = "";
  let urlResolve;
  let urlReject;
  const urlPromise = new Promise((resolveUrl, reject) => {
    urlResolve = resolveUrl;
    urlReject = reject;
  });
  const timer = setTimeout(() => {
    urlReject(new Error(`Timed out waiting for RESPECT_MCP_HTTP_URL line.\nstdout:\n${stdout}\nstderr:\n${stderr}`));
  }, 30_000);

  child.stdout.on("data", (chunk) => {
    stdout += chunk.toString();
    for (const line of stdout.split(/\r?\n/)) {
      if (line.startsWith("RESPECT_MCP_HTTP_URL=")) {
        clearTimeout(timer);
        urlResolve(line.slice("RESPECT_MCP_HTTP_URL=".length).trim());
        return;
      }
    }
  });
  child.stderr.on("data", (chunk) => { stderr += chunk.toString(); });
  child.on("error", (error) => {
    clearTimeout(timer);
    urlReject(error);
  });
  child.on("exit", (code, signal) => {
    clearTimeout(timer);
    urlReject(new Error(
      `Sample.McpHttp exited before reporting its URL (code ${code}, signal ${signal}).\nstdout:\n${stdout}\nstderr:\n${stderr}`));
  });

  return {
    child,
    urlPromise,
    stderr: () => stderr,
    async stop() {
      if (child.exitCode !== null || child.signalCode !== null) {
        return;
      }

      const exited = new Promise((resolveExit) => child.once("exit", resolveExit));
      child.kill("SIGTERM");
      const graceful = await Promise.race([
        exited.then(() => true),
        new Promise((resolveTimeout) => setTimeout(() => resolveTimeout(false), 5000)),
      ]);
      if (!graceful) {
        child.kill("SIGKILL");
        await exited;
      }
    },
  };
}

function rawRequest(url, {
  method = "POST",
  headers = {},
  body,
} = {}) {
  return new Promise((resolveRequest, reject) => {
    const parsed = new URL(url);
    const request = http.request({
      hostname: parsed.hostname,
      port: parsed.port,
      path: parsed.pathname + parsed.search,
      method,
      headers,
    }, (response) => {
      const chunks = [];
      response.on("data", (chunk) => chunks.push(chunk));
      response.on("end", () => {
        const text = Buffer.concat(chunks).toString("utf8");
        resolveRequest({ status: response.statusCode, headers: response.headers, text });
      });
    });
    request.on("error", reject);
    if (body !== undefined) {
      request.write(body);
    }
    request.end();
  });
}

function parseSseMessages(text) {
  const messages = [];
  for (const block of text.split(/\r?\n\r?\n/)) {
    const data = block
      .split(/\r?\n/)
      .filter((line) => line.startsWith("data:"))
      .map((line) => line.slice(5).trimStart())
      .join("\n");
    if (data.length > 0) {
      messages.push(JSON.parse(data));
    }
  }
  return messages;
}

async function postJson(url, payload, { headers = {}, sessionId, origin, host } = {}) {
  const requestHeaders = {
    "Content-Type": "application/json",
    Accept: "application/json, text/event-stream",
    ...headers,
  };
  if (sessionId !== undefined) {
    requestHeaders["Mcp-Session-Id"] = sessionId;
  }
  if (origin !== undefined) {
    requestHeaders.Origin = origin;
  }
  if (host !== undefined) {
    requestHeaders.Host = host;
  }

  const body = typeof payload === "string" ? payload : JSON.stringify(payload);
  const response = await rawRequest(url, { method: "POST", headers: requestHeaders, body });
  return response;
}

function parseRpcBody(response) {
  const contentType = response.headers["content-type"] ?? "";
  if (contentType.includes("text/event-stream")) {
    const messages = parseSseMessages(response.text);
    assert.ok(messages.length > 0, `expected SSE messages, got ${response.text}`);
    return messages[messages.length - 1];
  }
  return JSON.parse(response.text);
}

function modernRequest(id, method, params = {}, capabilities = {}) {
  return {
    jsonrpc: "2.0",
    id,
    method,
    params: {
      ...params,
      _meta: {
        "io.modelcontextprotocol/protocolVersion": MODERN_VERSION,
        "io.modelcontextprotocol/clientCapabilities": capabilities,
        "io.modelcontextprotocol/clientInfo": { name: "respect-http-conformance", version: "1.0.0" },
      },
    },
  };
}

function assertSuccessEnvelope(structured, expected) {
  const {
    message = "Hello, Ada!",
    times = 1,
    command = "greet",
    commandId = "sample.greet",
  } = expected ?? {};

  assert.equal(structured.contractVersion, 2);
  assert.equal(structured.command, command);
  assert.equal(structured.commandId, commandId);
  assert.equal(structured.status, "Success");
  assert.equal(structured.exitCode, 0);
  assert.deepEqual(structured.data, { message, times });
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

function assertToolContentMatchesEnvelope(result, label = "tool result") {
  assert.ok(Array.isArray(result.content), `${label}: content must be an array`);
  assert.ok(result.content.length > 0, `${label}: content must not be empty`);
  const textBlocks = result.content.filter((block) => block.type === "text");
  assert.ok(textBlocks.length > 0, `${label}: expected at least one text content block`);
  const last = textBlocks[textBlocks.length - 1];
  const parsed = JSON.parse(last.text);
  assert.deepEqual(parsed, result.structuredContent, `${label}: trailing JSON text must equal structuredContent`);
}

const tests = [];

function test(group, name, run) {
  tests.push({ group, name, run });
}

let endpointUrl;
let serverHandle;
let originHeader;
let hostHeader;

async function withSdkClient(callback) {
  const transport = new StreamableHTTPClientTransport(new URL(endpointUrl));
  const client = new Client({ name: "respect-http-conformance", version: "1.0.0" });
  try {
    await client.connect(transport);
    return await callback(client, transport);
  } finally {
    await client.close().catch(() => {});
  }
}

test("sample-process", "serves loopback HTTP and reports a parseable endpoint URL", async () => {
  assert.match(endpointUrl, /^http:\/\/127\.0\.0\.1:\d+\/mcp$/);
  const response = await postJson(endpointUrl, modernRequest(1, "server/discover"));
  assert.equal(response.status, 200);
});

test("official-sdk http (legacy 2025-11-25)", "StreamableHTTPClientTransport connects and establishes a session", async () => {
  await withSdkClient(async (client, transport) => {
    assert.equal(transport.sessionId !== undefined && transport.sessionId.length > 0, true);
    assert.equal(transport.protocolVersion, "2025-11-25");
    assert.equal(client.getServerVersion()?.name, "mcp-http");
    assert.equal(client.getServerVersion()?.version, "1.0.0");
    const capabilities = client.getServerCapabilities();
    assert.ok(capabilities?.tools);
    assert.ok(capabilities?.resources);
    const ping = await client.ping();
    assert.deepEqual(ping, {});
  });
});

test("official-sdk http (legacy 2025-11-25)", "tools/list advertises schema, outputSchema, and annotations", async () => {
  await withSdkClient(async (client) => {
    const { tools } = await client.listTools();
    assert.equal(tools.length, 1);
    const tool = tools[0];
    assert.equal(tool.name, "sample.greet");
    assert.equal(tool.title, "mcp-http greet");
    assert.match(tool.description, /Greet someone\./);
    assert.equal(tool.annotations?.readOnlyHint, true);

    const input = tool.inputSchema;
    assert.equal(input.type, "object");
    assert.deepEqual(input.required, ["name"]);
    assert.equal(input.properties.name.type, "string");
    assert.equal(input.properties.times.type, "integer");
    assert.equal(input.properties.times.default, 1);
    assert.equal(input.properties.upper.type, "boolean");
    assert.equal(input.additionalProperties, false);

    const output = tool.outputSchema;
    assert.equal(output.type, "object");
    assert.equal(output.properties.data.type, undefined);
    assert.equal(output.if.properties.status.const, "Success");
    assert.deepEqual(output.if.required, ["status"]);
    assert.equal(output.then.properties.data.type, "object");
    assert.deepEqual(output.then.properties.data.required, ["message", "times"]);
    assert.equal(output.then.properties.data.properties.message.type, "string");
    assert.equal(output.then.properties.data.properties.times.type, "integer");

    const validateOutput = new AjvJsonSchemaValidator().getValidator(output);
    const successEnvelope = {
      contractVersion: 2,
      command: "greet",
      commandId: "sample.greet",
      status: "Success",
      exitCode: 0,
      data: { message: "Hello, Ada!", times: 1 },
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
    assert.equal(
      validateOutput({
        ...failureEnvelope,
        status: "Failure",
        exitCode: 1,
        data: { message: "partial failure data", extra: true },
      }).valid,
      true);
  });
});

test("official-sdk http (legacy 2025-11-25)", "tools/call returns structuredContent and matching JSON text", async () => {
  await withSdkClient(async (client) => {
    const result = await client.callTool({
      name: "sample.greet",
      arguments: { name: "Ada", times: 2, upper: true },
    });
    assert.equal(result.isError, false);
    assertSuccessEnvelope(result.structuredContent, { message: "HELLO, Ada!", times: 2 });
    assert.equal(result.content.length, 2);
    assert.equal(result.content[0].type, "text");
    assert.equal(result.content[0].text, "HELLO, Ada!\nHELLO, Ada!");
    assertToolContentMatchesEnvelope(result, "successful call");
  });
});

test("official-sdk http (legacy 2025-11-25)", "invalid arguments produce isError envelopes with RCL diagnostics", async () => {
  await withSdkClient(async (client) => {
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

    const missing = await client.callTool({ name: "sample.greet", arguments: {} });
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

test("official-sdk http (legacy 2025-11-25)", "unknown tool and unknown resource are protocol errors", async () => {
  await withSdkClient(async (client) => {
    await assert.rejects(
      () => client.callTool({ name: "nope", arguments: {} }),
      (error) => error.code === -32602);
    await assert.rejects(
      () => client.readResource({ uri: "respect://missing" }),
      (error) => error.code === -32002);
  });
});

test("official-sdk http (legacy 2025-11-25)", "resources/list, templates/list, and read work over HTTP", async () => {
  await withSdkClient(async (client) => {
    const { resources } = await client.listResources();
    assert.deepEqual(
      resources.map((resource) => resource.uri),
      ["respect://commands", "respect://schema/output"]);
    assert.equal(resources[0].name, "commands");
    assert.equal(resources[0].mimeType, "application/json");
    assert.equal(resources[1].name, "output-schema");
    assert.equal(resources[1].mimeType, "application/schema+json");

    const { resourceTemplates } = await client.listResourceTemplates();
    assert.equal(resourceTemplates.some((template) => template.uriTemplate === "respect://commands/{id}"), true);

    const commands = await client.readResource({ uri: "respect://commands" });
    assert.equal(commands.contents.length, 1);
    assert.equal(commands.contents[0].mimeType, "application/json");
    const commandsDocument = JSON.parse(commands.contents[0].text);
    assert.equal(commandsDocument.contractVersion, 1);
    assert.equal(commandsDocument.server, "mcp-http");
    assert.equal(commandsDocument.commands.some((entry) => entry.id === "sample.greet"), true);

    const command = await client.readResource({ uri: "respect://commands/sample.greet" });
    assert.equal(command.contents[0].mimeType, "application/json");
    const commandDocument = JSON.parse(command.contents[0].text);
    assert.equal(commandDocument.id, "sample.greet");
    assert.deepEqual(commandDocument.path, ["greet"]);

    const output = await client.readResource({ uri: "respect://schema/output" });
    assert.equal(output.contents[0].mimeType, "application/schema+json");
    const outputDocument = JSON.parse(output.contents[0].text);
    assert.equal(outputDocument.type, "object");
    assert.equal(outputDocument.properties.status.enum.includes("Success"), true);
  });
});

test("session behavior", "legacy header required, unknown session 404, DELETE terminates", async () => {
  const initialize = {
    jsonrpc: "2.0",
    id: 1,
    method: "initialize",
    params: {
      protocolVersion: "2025-06-18",
      capabilities: {},
      clientInfo: { name: "respect-http-conformance", version: "1.0.0" },
    },
  };

  const initResponse = await postJson(endpointUrl, initialize, { origin: originHeader });
  assert.equal(initResponse.status, 200);
  assert.match(initResponse.headers["content-type"], /^application\/json\b/);
  const sessionId = initResponse.headers["mcp-session-id"];
  assert.ok(sessionId && sessionId.length > 0);

  const notification = await postJson(endpointUrl, {
    jsonrpc: "2.0",
    method: "notifications/initialized",
  }, { sessionId, origin: originHeader });
  assert.equal(notification.status, 202);
  assert.equal(notification.text, "");

  const list = await postJson(endpointUrl, {
    jsonrpc: "2.0",
    id: 2,
    method: "tools/list",
  }, { sessionId, origin: originHeader });
  assert.equal(list.status, 200);
  assert.equal(parseRpcBody(list).result.tools[0].name, "sample.greet");

  const missingHeader = await postJson(endpointUrl, {
    jsonrpc: "2.0",
    id: 3,
    method: "tools/list",
  }, { origin: originHeader });
  assert.equal(missingHeader.status, 400);

  const unknownSession = await postJson(endpointUrl, {
    jsonrpc: "2.0",
    id: 4,
    method: "tools/list",
  }, { sessionId: "does-not-exist", origin: originHeader });
  assert.equal(unknownSession.status, 404);

  const deleted = await rawRequest(endpointUrl, {
    method: "DELETE",
    headers: { "Mcp-Session-Id": sessionId, Origin: originHeader },
  });
  assert.equal(deleted.status, 200);

  const afterDelete = await postJson(endpointUrl, {
    jsonrpc: "2.0",
    id: 5,
    method: "tools/list",
  }, { sessionId, origin: originHeader });
  assert.equal(afterDelete.status, 404);

  const deleteAgain = await rawRequest(endpointUrl, {
    method: "DELETE",
    headers: { "Mcp-Session-Id": sessionId, Origin: originHeader },
  });
  assert.equal(deleteAgain.status, 404);
});

test("raw modern HTTP (2026-07-28)", "server/discover, tools/list, and tools/call are stateless", async () => {
  const discover = await postJson(endpointUrl, modernRequest(1, "server/discover"), { origin: originHeader });
  assert.equal(discover.status, 200);
  assert.equal(discover.headers["mcp-session-id"], undefined);
  const discoverMessage = parseRpcBody(discover);
  const discovered = discoverMessage.result;
  assert.deepEqual(discovered.supportedVersions, [MODERN_VERSION]);
  assert.equal(discovered.resultType, "complete");
  assert.equal(discovered.ttlMs, 0);
  assert.equal(discovered.cacheScope, "public");
  assert.equal(discovered._meta["io.modelcontextprotocol/serverInfo"].name, "mcp-http");
  assert.ok(discovered.capabilities.tools);
  assert.ok(discovered.capabilities.resources);

  const list = await postJson(endpointUrl, modernRequest(2, "tools/list"), { origin: originHeader });
  assert.equal(list.status, 200);
  assert.equal(list.headers["mcp-session-id"], undefined);
  const listResult = parseRpcBody(list).result;
  assert.equal(listResult.resultType, "complete");
  assert.equal(listResult.ttlMs, 0);
  assert.equal(listResult.cacheScope, "public");
  assert.equal(listResult.tools[0].name, "sample.greet");
  assert.equal(listResult.tools[0].outputSchema.if.properties.status.const, "Success");

  const call = await postJson(endpointUrl, modernRequest(3, "tools/call", {
    name: "sample.greet",
    arguments: { name: "Modern" },
  }), { origin: originHeader });
  assert.equal(call.status, 200);
  assert.equal(call.headers["mcp-session-id"], undefined);
  const callResult = parseRpcBody(call).result;
  assert.equal(callResult.resultType, "complete");
  assert.equal(callResult.isError, false);
  assertSuccessEnvelope(callResult.structuredContent, { message: "Hello, Modern!", times: 1 });

  const failure = await postJson(endpointUrl, modernRequest(4, "tools/call", {
    name: "sample.greet",
    arguments: { name: "Modern", times: "two" },
  }), { origin: originHeader });
  const failureResult = parseRpcBody(failure).result;
  assert.equal(failureResult.isError, true);
  assertErrorEnvelope(failureResult.structuredContent, { code: "RCL1006", target: "times" });
});

test("raw HTTP security", "default Host and Origin loopback guards reject foreign requests", async () => {
  const modern = modernRequest(10, "tools/list");

  const badHost = await postJson(endpointUrl, modern, { host: "attacker.example" });
  assert.equal(badHost.status, 403);

  const badOrigin = await postJson(endpointUrl, modern, { origin: "https://attacker.example" });
  assert.equal(badOrigin.status, 403);

  const sameOrigin = await postJson(endpointUrl, modern, { origin: originHeader });
  assert.equal(sameOrigin.status, 200);

  const noOrigin = await postJson(endpointUrl, modern);
  assert.equal(noOrigin.status, 200);

  const badHostWithOrigin = await postJson(endpointUrl, modern, {
    host: "attacker.example",
    origin: originHeader,
  });
  assert.equal(badHostWithOrigin.status, 403);

  const loopbackHost = await postJson(endpointUrl, modern, { host: hostHeader });
  assert.equal(loopbackHost.status, 200);
});

test("raw HTTP methods", "unsupported methods return 405 with Allow header", async () => {
  const response = await rawRequest(endpointUrl, { method: "PUT", headers: { Origin: originHeader } });
  assert.equal(response.status, 405);
  assert.equal(response.headers.allow, "GET, POST, DELETE");
});

// ---------------------------------------------------------------------------
// Run
// ---------------------------------------------------------------------------

let passed = 0;
let failed = 0;
let currentGroup = null;

serverHandle = startServer();
try {
  endpointUrl = await serverHandle.urlPromise;
  const parsed = new URL(endpointUrl);
  originHeader = parsed.origin;
  hostHeader = parsed.host;

  console.log("Respect.CommandLine MCP Streamable HTTP conformance");
  console.log(`server: ${serverPath}`);
  console.log(`endpoint: ${endpointUrl}`);
  console.log("official SDK: @modelcontextprotocol/sdk 1.32.2 (legacy protocol 2025-11-25)");
  console.log(`modern protocol checked at wire level: ${MODERN_VERSION}`);
  console.log("");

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
      const details = (error?.stack ?? String(error));
      console.log(`        ${details.split("\n").join("\n        ")}`);
      if (serverHandle.stderr().trim().length > 0) {
        console.log(`        server stderr:\n        ${serverHandle.stderr().trim().split("\n").join("\n        ")}`);
      }
    }
  }
} catch (error) {
  failed += 1;
  console.error(error?.stack ?? String(error));
  if (serverHandle.stderr().trim().length > 0) {
    console.error(`server stderr:\n${serverHandle.stderr()}`);
  }
} finally {
  await serverHandle.stop();
}

console.log("");
console.log(`Summary: ${passed} passed, ${failed} failed.`);

if (failed > 0) {
  process.exitCode = 1;
}
