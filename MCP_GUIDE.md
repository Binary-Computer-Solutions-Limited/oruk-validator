# Open Referral UK — MCP Server Guide

This guide explains how to connect AI assistants (desktop apps, coding IDEs, or local models via Ollama) to the Open Referral UK validator using the **Model Context Protocol (MCP)**.

Instead of asking an AI model to guess HSDS-UK schema rules from memory, the MCP server gives the assistant direct access to the deterministic validation engine in `OpenReferralApi.Core` — allowing it to validate live feeds, inspect non-HSDS APIs, look up exact HSDS entity schemas, and test candidate JSON records offline.

- **Non-developers** (data publishers, analysts, service leads): start at [Part 1: Using MCP Without Coding](#part-1-guide-for-non-developers).
- **Ollama users** (100% local AI with Docker): jump to [Using With Ollama (Local AI)](#using-with-ollama-local-ai).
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

#### Option B — Run Locally With Docker (Recommended — No .NET Required)

Requires only [Docker Desktop](https://www.docker.com/products/docker-desktop/) (no .NET SDK or developer tooling).

1. Build the lightweight MCP image once (or pull it if your team publishes it to a container registry):
   ```bash
   docker build -f Dockerfile.mcp -t openreferral-mcp .
   ```
2. Add the following to your AI client's MCP configuration file (for example `claude_desktop_config.json` in Claude Desktop, or MCP settings in Antigravity / VS Code):
   ```json
   {
     "mcpServers": {
       "openreferral": {
         "command": "docker",
         "args": ["run", "-i", "--rm", "openreferral-mcp"]
       }
     }
   }
   ```
3. Restart your AI assistant. You should see the `openreferral` tools available (for example `validate_feed`, `inspect_source_api`, `get_hsds_entity_schema`).

> **Tip:** To run a local HTTP server instead (useful for browser-based clients like Open WebUI), start it with `docker compose -f docker-compose.mcp.yml up --build` and connect to `http://localhost:6969/mcp`.

#### Option C — Run Locally With .NET (No Docker)

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download) installed and a local copy of this repository.

1. Build once in a terminal inside the repository folder:
   ```bash
   dotnet build OpenReferralApi.Mcp/OpenReferralApi.Mcp.csproj -c Release
   ```
2. Add the following to your AI client's MCP configuration file, replacing `<REPO_PATH>` with your local folder path:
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
3. Restart your AI assistant.

### Safety & Privacy Notes

- **Read-only checks**: All built-in tools only inspect and validate data; they never modify upstream APIs.
- **No credentials forwarded by default**: `OpenApiValidation:AllowUserSuppliedAuth` defaults to `false`.
- **No external AI required**: If you pair the local MCP server with **Ollama**, source API samples and validation checks stay entirely on your own machine.

---

## Using With Ollama (Local AI)

Ollama runs local open-weight models and exposes tool-calling APIs, while an **MCP client** (web UI, CLI, IDE, or script) connects Ollama to this MCP server so the model can run deterministic validation and schema lookups completely offline.

### Step 1: Choose & Configure a Tool-Capable Model

Pick an Ollama model that supports **function/tool calling** (check capabilities with `ollama show <model>`):

| Hardware | Recommended Model | Pull Command |
| :--- | :--- | :--- |
| 8–16 GB RAM/VRAM | `qwen3:8b` or `qwen2.5:7b` | `ollama pull qwen3:8b` |
| 24–32+ GB RAM/VRAM | `qwen3.6:27b` or `qwen3:14b` | `ollama pull qwen3.6:27b` |

> **Note on `*-coder` models:** Coding-focused variants like `qwen2.5-coder:7b` frequently emit raw JSON tool calls without the `<tool_call>` tags Ollama expects, causing clients like `mcphost` to print JSON instead of executing the tool. Prefer general tool-calling models (`qwen3`, `qwen3.6`, `qwen2.5`, or `llama3.1`/`llama3.3`).

#### Recommended: Create an `oruk-assistant` Modelfile

Ollama defaults to a small context window (`4096` tokens) on many models, which can truncate MCP tool definitions and HSDS schemas. Create a `Modelfile` with a larger context window, low temperature, and Open Referral guardrails:

```dockerfile
FROM qwen3:8b

# Qwen3 thinking models require temperature ~0.6 + repeat_penalty > 1 to avoid repetition loops.
PARAMETER num_ctx 32768
PARAMETER temperature 0.6
PARAMETER top_p 0.95
PARAMETER top_k 20
PARAMETER repeat_penalty 1.15

SYSTEM """
You are an Open Referral UK (HSDS-UK) validation and data mapping assistant.
Always use the MCP tools to validate feeds, inspect source APIs, fetch exact HSDS entity schemas, and verify candidate JSON payloads with validate_payload.
Never guess or invent HSDS required fields from memory — call get_hsds_entity_schema first.
Call each required tool once, then answer clearly and concisely in a single response without repeating yourself or re-calling tools with the same arguments.
"""
```

Build the configured local model once:

```bash
ollama create oruk-assistant -f Modelfile
```

*(Swap `FROM qwen3:8b` for any larger tool-capable model you have installed, e.g. `qwen3.6:27b`.)*

### Step 2: Connect Ollama to the Docker MCP Server

Choose whichever client fits your workflow:

#### A. Browser Chat UI for Non-Developers — Open WebUI + Streamable HTTP MCP

1. Start the Streamable HTTP MCP server:
   ```bash
   docker compose -f docker-compose.mcp.yml up -d --build
   ```
   This exposes `http://localhost:6969/mcp` (from inside another Docker container, use `http://host.docker.internal:6969/mcp`).
2. In **Open WebUI** (connected to your local Ollama instance):
   - Go to **Admin Panel → Settings → External Tools**.
   - Click **+** to add a new tool server:
     - **Type**: `MCP (Streamable HTTP)`
     - **URL**: `http://host.docker.internal:6969/mcp` *(or `http://localhost:6969/mcp` if Open WebUI is not running in Docker)*
     - **Auth**: `None`
   - Save, start a new chat with `oruk-assistant`, and enable the Open Referral tools in the chat input bar.

#### B. Terminal Chat (Zero UI) — `mcphost` + Stdio Docker Image

[`mcphost`](https://github.com/mark3labs/mcphost) is a separate CLI tool (not bundled with Ollama) that connects Ollama models to MCP servers.

1. Install `mcphost` (requires Go 1.23+, e.g. `brew install go` on macOS):
   ```bash
   go install github.com/mark3labs/mcphost@latest
   export PATH="$PATH:$(go env GOPATH)/bin"   # add to ~/.zshrc or ~/.bashrc
   ```
2. Build the lightweight stdio image:
   ```bash
   docker build -f Dockerfile.mcp -t openreferral-mcp .
   ```
3. Create an `mcp.json` file:
   ```json
   {
     "mcpServers": {
       "openreferral": {
         "command": "docker",
         "args": ["run", "-i", "--rm", "openreferral-mcp"]
       }
     }
   }
   ```
4. Launch an interactive Ollama session with MCP tools attached:
   ```bash
   mcphost -m ollama:oruk-assistant --config mcp.json --stream=false
   ```
   *(Pass `--stream=false` to prevent `mcphost`'s terminal box from re-printing repeatedly while streaming in IDE terminals.)*

#### C. VS Code (Continue / Cline) + Ollama + Stdio Docker Image

1. Select **Ollama** as your model provider (`http://localhost:11434`, model `oruk-assistant`).
2. Add the Docker MCP server to the extension's MCP settings:
   ```json
   {
     "mcpServers": {
       "openreferral": {
         "command": "docker",
         "args": ["run", "-i", "--rm", "openreferral-mcp"]
       }
     }
   }
   ```

#### D. Programmatic Agent Loop (Python + Ollama + Docker MCP)

For automated pipelines, batch feed checks, or mapping generation scripts, wire the official `ollama` and `mcp` Python SDKs directly to the Docker image:

```bash
pip install ollama mcp
```

```python
import asyncio
import ollama
from mcp import ClientSession, StdioServerParameters
from mcp.client.stdio import stdio_client

MODEL = "oruk-assistant"

async def run_agent(prompt: str) -> None:
    server = StdioServerParameters(
        command="docker",
        args=["run", "-i", "--rm", "openreferral-mcp"],
    )

    async with stdio_client(server) as (read, write):
        async with ClientSession(read, write) as session:
            await session.initialize()
            mcp_tools = (await session.list_tools()).tools

            ollama_tools = [
                {
                    "type": "function",
                    "function": {
                        "name": t.name,
                        "description": t.description or "",
                        "parameters": t.inputSchema,
                    },
                }
                for t in mcp_tools
            ]

            messages = [{"role": "user", "content": prompt}]

            while True:
                response = ollama.chat(model=MODEL, messages=messages, tools=ollama_tools)
                msg = response["message"]
                messages.append(msg)

                tool_calls = msg.get("tool_calls") or []
                if not tool_calls:
                    print(msg["content"])
                    return

                for call in tool_calls:
                    fn = call["function"]
                    result = await session.call_tool(fn["name"], fn.get("arguments", {}))
                    tool_output = "\n".join(
                        c.text for c in result.content if hasattr(c, "text")
                    )
                    messages.append({"role": "tool", "content": tool_output})

asyncio.run(run_agent("List configured HSDS profiles and show the required fields for an HSDS-UK-3.0 service."))
```

### Ollama Tuning Tips

- **Always set `num_ctx` to at least `16384`–`32768`**: smaller context windows cause models to drop tool schemas mid-conversation.
- **Qwen3 sampling settings**: for `qwen3` thinking models (`qwen3:8b`, `qwen3:14b`, `qwen3.6:27b`), use `temperature 0.6`, `top_p 0.95`, `top_k 20`, and `repeat_penalty 1.15` — very low temperatures (`0.0`–`0.2`) with `repeat_penalty 1` cause Qwen3 to repeat output loops. For non-thinking models (`qwen2.5`, `llama3.1`), `temperature 0.2` works well.
- **Prefer MCP Tools over Resources on smaller models**: every HSDS catalog lookup (`list_hsds_profiles`, `list_hsds_entities`, `get_hsds_entity_schema`) is exposed as a standard MCP Tool in addition to MCP Resources so Ollama tool-calling loops work without resource-protocol support.
- **Testing local APIs from Docker**: if the API you are validating or inspecting runs on your host machine, pass `http://host.docker.internal:<port>` instead of `http://localhost:<port>`.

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

#### 3. Docker Images (Stdio & Streamable HTTP)

Two Docker workflows are included:

- **Lightweight stdio image (`Dockerfile.mcp`)** — built on `mcr.microsoft.com/dotnet/runtime:10.0` (non-root, bundles `Mocks/` fixtures for `hsds://examples`):
  ```bash
  docker build -f Dockerfile.mcp -t openreferral-mcp .

  # Smoke test JSON-RPC over stdio
  printf '%s\n' \
    '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"cli","version":"1.0"}}}' \
    '{"jsonrpc":"2.0","method":"notifications/initialized"}' \
    '{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}' \
  | docker run -i --rm openreferral-mcp
  ```
- **Standalone Streamable HTTP server (`docker-compose.mcp.yml`)** — runs `OpenReferralApi` with `ORUK_API_Mcp__Enabled=true` and no MongoDB dependency:
  ```bash
  docker compose -f docker-compose.mcp.yml up --build
  # Endpoint available at http://localhost:6969/mcp
  ```

Pass custom profile URLs or config overrides via `-e ORUK_API_*` environment variables on `docker run`.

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
- **Response repeats multiple times while working in `mcphost` + `qwen3:8b`**: Pass `--stream=false` to `mcphost` (stops terminal box redraw duplication during streaming) and ensure your `Modelfile` uses `temperature 0.6` and `repeat_penalty 1.15` (low temperatures cause repetition loops in Qwen3 thinking models).
- **Ollama prints raw JSON `{"name": "openreferral__...", "arguments": {...}}` instead of calling the tool**: The base model emitted JSON without the `<tool_call>` tags Ollama's parser requires (common with `qwen2.5-coder:7b`). Rebuild `oruk-assistant` from a stronger tool-calling model such as `qwen3:8b` or `qwen3.6:27b`.
- **Validating a localhost API from inside Docker**: Replace `localhost` with `host.docker.internal` in URLs passed to `validate_feed` / `inspect_source_api` when running the MCP server inside Docker Desktop.
