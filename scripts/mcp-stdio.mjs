import { spawn } from "node:child_process";
import { createInterface } from "node:readline";

const [assembly, tool, ...pairs] = process.argv.slice(2);
if (!assembly || pairs.some(pair => pair.indexOf("=") < 1)) {
    console.error("Usage: node scripts/mcp-stdio.mjs <server.dll> [tool [key=value ...]]");
    process.exit(2);
}

const args = Object.fromEntries(pairs.map(pair => {
    const separator = pair.indexOf("=");
    return [pair.slice(0, separator), pair.slice(separator + 1)];
}));
const server = spawn("dotnet", [assembly], { stdio: ["pipe", "pipe", "inherit"], windowsHide: true });
const closed = new Promise(resolve => {
    server.once("close", resolve);
    server.once("error", () => resolve(null));
});
server.stdin.on("error", () => {});
const lines = createInterface({ input: server.stdout, crlfDelay: Infinity })[Symbol.asyncIterator]();
const deadline = setTimeout(() => server.kill(), 30_000);
let nextId = 0;

function send(message) {
    server.stdin.write(JSON.stringify({ jsonrpc: "2.0", ...message }) + "\n");
}

async function request(method, params) {
    const id = ++nextId;
    const started = performance.now();
    send({ id, method, params });
    for (;;) {
        const { value, done } = await lines.next();
        if (done) throw new Error(`MCP server unavailable while waiting for ${method}.`);
        let message;
        try {
            message = JSON.parse(value);
        } catch {
            throw new Error("MCP stdout contained a non-JSON line.");
        }
        if (message.jsonrpc !== "2.0") throw new Error("Invalid JSON-RPC message.");
        if (message.id === undefined && typeof message.method === "string") continue;
        if (message.id !== id) throw new Error(`Unexpected MCP response ID for ${method}.`);

        const { result, error } = message;
        console.log(JSON.stringify({ method, elapsedMs: Math.round(performance.now() - started), result, error }));
        if (error || result?.isError) process.exitCode = 1;
        return result;
    }
}

try {
    const session = await request("initialize", {
        protocolVersion: "2025-11-25",
        capabilities: {},
        clientInfo: { name: "local-stdio-probe", version: "1.0.0" }
    });
    if (session?.protocolVersion !== "2025-11-25") throw new Error("MCP initialization failed.");
    send({ method: "notifications/initialized" });
    const listing = await request("tools/list");
    if (listing && tool) await request("tools/call", { name: tool, arguments: args });
} catch (error) {
    console.error(error.message);
    process.exitCode = 1;
} finally {
    server.stdin.end();
    if (await closed !== 0) process.exitCode = 1;
    clearTimeout(deadline);
}
