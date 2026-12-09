# Open Referral UK — MCP Server Guide

This guide explains how to connect AI assistants (desktop apps, coding IDEs, or local models via Ollama) to the Open Referral UK validator using the **Model Context Protocol (MCP)**.

Instead of asking an AI model to guess HSDS-UK schema rules from memory, the MCP server gives the assistant direct access to the deterministic validation engine in `OpenReferralApi.Core` — allowing it to validate live feeds, inspect non-HSDS APIs, look up exact HSDS entity schemas, and test candidate JSON records offline.

- **Non-developers** (data publishers, analysts, service leads): start at [Part 1: Using MCP Without Coding](#part-1-guide-for-non-developers).
- **Developers & operators**: jump to [Part 2: Developer & Operations Guide](#part-2-guide-for-developers).

---

## Part 1: Guide for Non-Developers

### What You Can Do With It

Once connected to an MCP-compatible AI assistant (such as Claude Desktop, Antigravity, VS Code, or a local Ollama chat client), you can work in plain English:

| Goal | Example Prompt |
| :--- | :--- |
| **Check a live directory feed** | *"Validate `https://example-council.gov.uk/oruk` against HSDS-UK-3.0 and summarize the top issues in plain English, grouped by priority."* |
| **Test a single endpoint** | *"Check only the `/services` endpoint at `https://example-council.gov.uk/oruk` against HSDS-UK-3.0."* |
| **Understand required HSDS fields** | *"What fields are required for an HSDS-UK-3.0 `service` record? Show me a valid example."* |
| **Plan a mapping from an existing API** | *"Inspect `https://api.example.org/v1/listings` and compare its fields against HSDS-UK-3.0 `service`, `organization`, and `location`. List what maps cleanly and what is missing."* |
| **Check a draft JSON record** | *"Validate this JSON object against the HSDS-UK-3.0 `service` schema and tell me what needs fixing: `{ ... }`"* |
| **Compare an OpenAPI spec to HSDS** | *"Compare `https://example.org/openapi.json` to HSDS-UK-3.0 and list any missing required endpoints."* |

### How to Connect Your AI Assistant

There are two ways to connect, depending on whether your team hosts the API for you or you are running it on your own machine.

#### Option A — Connect to a Team-Hosted Validator (Easiest)

If your technical team hosts `OpenReferralApi` with MCP enabled, ask them for the MCP URL (typically `https://<your-validator-host>/mcp`).

Add it in your AI client's MCP settings as a **Streamable HTTP** server:

```json
{
  "mcpServers": {
    "openreferral": {
      "url": "https://<your-validator-host>/mcp"
    }
  }
}
```

#### Option B — Run Locally on Your Machine

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download) installed and a local copy of this repository.

1. Build once in a terminal inside the repository folder:
   ```bash
   dotnet build OpenReferralApi.Mcp/OpenReferralApi.Mcp.csproj -c Release
   ```
2. Add the following to your AI client's MCP configuration file (for example, `claude_desktop_config.json` in Claude Desktop, or MCP server settings in Antigravity / VS Code), replacing `<REPO_PATH>` with your local folder path:
   ```json
   {
     "mcpServers": {
       "openreferral": {
         "command": "dotnet",
         "args": [
           "<REPO_PATH>/OpenReferralApi.Mcp/bin/Release/net10.0/OpenReferralApi.Mcp.dll"
         ]
       }
     }
   }
   ```
3. Restart your AI assistant. You should see the `openreferral` tools available (for example `validate_feed`, `inspect_source_api`, `get_hsds_entity_schema`).

### Safety & Privacy Notes

- **Read-only checks**: All built-in tools only inspect and validate data; they never modify upstream APIs.
- **No credentials forwarded by default**: `OpenApiValidation:AllowUserSuppliedAuth` defaults to `false`.
- **No external AI required**: If you pair the local MCP server with **Ollama**, source API samples and validation checks stay entirely on your own machine.

---

## Part 2: Guide for Developers

### Architecture

All MCP tools and resources live in a single transport-agnostic class library (`OpenReferralApi.Mcp.Core`) backed by `OpenReferralApi.Core`. Two thin hosts expose the exact same capabilities:

| Project | Role |
| :--- | :--- |
| `OpenReferralApi.Core` | Validation engine, schema resolution, profile discovery, `ISourceApiInspector`, and shared DI extension `AddOpenReferralCore(IConfiguration)` |
| `OpenReferralApi.Mcp.Core` | Shared MCP tools (`[McpServerToolType]`), resources (`[McpServerResourceType]`), `IHsdsSchemaCatalogService`, and token-efficient response DTOs |
| `OpenReferralApi.Mcp` | Standalone **stdio** MCP console host (logs forced to `stderr`) |
| `OpenReferralApi` | ASP.NET Core Web API host mounting **Streamable HTTP** MCP at `/mcp` when `Mcp:Enabled` is `true` |
| `OpenReferralApi.Mcp.Tests` | NUnit 4 unit & transport integration tests (stdio + HTTP) |

### Running Locally

#### 1. Stdio Transport (`OpenReferralApi.Mcp`)

Run directly during development:

```bash
dotnet run --project OpenReferralApi.Mcp/OpenReferralApi.Mcp.csproj
```

Or build once and point any stdio MCP client at the compiled DLL (faster startup for repeated client sessions):

```bash
dotnet build OpenReferralApi.Mcp/OpenReferralApi.Mcp.csproj --configuration Release
```

Quick JSON-RPC smoke test from the shell:

```bash
printf '%s\n' \
  '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"cli","version":"1.0"}}}' \
  '{"jsonrpc":"2.0","method":"notifications/initialized"}' \
  '{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}' \
| dotnet OpenReferralApi.Mcp/bin/Release/net10.0/OpenReferralApi.Mcp.dll
```

#### 2. Streamable HTTP Transport (`OpenReferralApi`)

The HTTP MCP endpoint is **disabled by default** in `OpenReferralApi/appsettings.json` (`Mcp:Enabled = false`) and enabled in `OpenReferralApi/appsettings.Development.json`.

Start the API in Development mode (Swagger at `http://localhost:6969`, MCP at `http://localhost:6969/mcp`):

```bash
dotnet run --project OpenReferralApi/OpenReferralApi.csproj
```

Enable explicitly in non-Development environments via environment variable:

```bash
ORUK_API_Mcp__Enabled=true dotnet run --project OpenReferralApi/OpenReferralApi.csproj
```

The HTTP endpoint uses the existing `"fixed"` rate-limiter policy configured under `RateLimiting`.

#### 3. Using With Local Ollama Models

Any tool-calling local model in Ollama (for example `qwen2.5-coder:7b`, `qwen2.5-coder:32b`, or `qwen3.6:27b`) can drive this MCP server through an MCP-enabled local host (such as Antigravity, VS Code + Continue/Cline, Open WebUI, or `mcphost`):

1. Ensure your local model is pulled in Ollama:
   ```bash
   ollama list
   ```
2. Point your MCP client at the stdio command or `http://localhost:6969/mcp`.
3. Tool outputs are intentionally compacted (deduplicated error clusters, bounded property trees, single-entity schema slices) so 7B–32B models stay well within context limits.

---

### MCP Tools Reference

| Tool Name | Key Parameters | Purpose |
| :--- | :--- | :--- |
| `discover_feed` | `baseUrl`, `ownSchemaUrl?` | Auto-discovers a feed's HSDS profile version and OpenAPI spec URL. |
| `validate_feed` | `baseUrl`, `profile?`, `ownSchemaUrl?`, `maxErrorClusters?` | Runs full deterministic validation and returns compact deduplicated error clusters plus per-endpoint status. |
| `test_endpoint` | `baseUrl`, `endpointPath`, `profile?` | Filters the HSDS spec to a single path (e.g. `/services`) and tests only that endpoint. |
| `compare_hsds_spec` | `feedSpecUrl`, `profile?` | Diffs a feed's OpenAPI specification against a canonical HSDS profile. |
| `validate_payload` | `payloadJson`, `entity?`, `profile?`, `schemaJson?`, `allowAdditionalProperties?` | Validates a single JSON object offline against an HSDS entity schema or inline JSON Schema. Ideal inner loop when building data mappings. |
| `inspect_source_api` | `url`, `maxDepth?`, `maxProperties?` | Fetches an arbitrary non-HSDS API endpoint or OpenAPI doc (JSON/YAML) and returns a compact structural digest (inferred types, nullability, samples, endpoints). |
| `inspect_source_sample` | `content`, `maxDepth?`, `maxProperties?` | Same compact structural digest for inline JSON/YAML text with no HTTP calls. |
| `list_hsds_profiles` | *(none)* | Lists configured HSDS profile versions (`Specification:Urls`) and default profile. |
| `list_hsds_entities` | `profile?` | Lists all schema entities and endpoints defined in a profile. |
| `get_hsds_entity_schema` | `entity`, `profile?` | Returns the resolved JSON Schema slice for a single entity (supports singular/plural aliases such as `services` → `service`). |

### MCP Resources Reference

| Resource URI Template | Description |
| :--- | :--- |
| `hsds://profiles` | Configured HSDS profile versions and spec URLs. |
| `hsds://{profile}/entities` | Schema entity names and endpoint list for a profile. |
| `hsds://{profile}/schemas/{entity}` | Resolved JSON Schema slice for one entity. |
| `hsds://examples` | Index of canonical mock fixture files (`OpenReferralApi/Mocks`). |
| `hsds://examples/{variant}/{name}` | Specific canonical fixture JSON (e.g. `hsds://examples/V3.0-UK-Default/service_full`). |

---

### Configuration Reference

Configure under `"Mcp"` in `appsettings.json` or via `ORUK_API_Mcp__*` environment variables:

| Key | Default | Description |
| :--- | :--- | :--- |
| `Mcp:Enabled` | `false` (`true` in Dev) | Enables the Streamable HTTP MCP endpoint inside `OpenReferralApi`. |
| `Mcp:EndpointPath` | `"/mcp"` | Route path for the HTTP MCP endpoint. |
| `Mcp:MaxErrorClusters` | `25` | Max deduplicated error clusters returned per validation tool response. |
| `Mcp:MaxResourceCharacters` | `65536` | Max characters returned by entity schema lookups before truncation. |
| `Mcp:MocksDirectory` | *(auto-detected)* | Optional explicit path to canonical mock fixture JSON files. |

Profile URLs are configured via the existing `Specification:Urls` section (or `ORUK_API_Specification__UrlsJson`).

---

### Testing & Extending

Run the MCP test suite:

```bash
dotnet test OpenReferralApi.Mcp.Tests/OpenReferralApi.Mcp.Tests.csproj --configuration Release --verbosity normal
```

To add a new tool or resource:
1. Add a `[McpServerTool(Name = "...")]` method inside a `[McpServerToolType]` class in `OpenReferralApi.Mcp.Core/Tools/` (or `[McpServerResource]` in `OpenReferralApi.Mcp.Core/Resources/`).
2. Tools and resources are auto-discovered by `WithOpenReferralToolsAndResources()` for **both** stdio and HTTP hosts—no transport wiring changes needed.
3. Add unit tests in `OpenReferralApi.Mcp.Tests`.

### Troubleshooting

- **`POST /mcp` returns `404`**: Check that `Mcp:Enabled` is `true` (it defaults to `false` outside Development).
- **Stdio client fails to parse JSON**: Never write to `Console.WriteLine` or stdout logging in `OpenReferralApi.Mcp`; all logs must stay routed to `stderr` (`LogToStandardErrorThreshold = LogLevel.Trace`).
- **`validate_payload` reports schema truncation**: Increase `Mcp:MaxResourceCharacters` if validating against a very large fully-resolved entity schema.
- **Self-signed local HTTPS feeds**: Set `Security:ValidateSslCertificates` to `false` in local development only (`ORUK_API_Security__ValidateSslCertificates=false`).
