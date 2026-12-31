import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import { readFileSync } from "node:fs";
import { createServer } from "node:http";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";

const execute = promisify(execFile);
const runner = fileURLToPath(new URL("../scripts/evaluate-ai-agent.mjs", import.meta.url));
const fixtures = JSON.parse(readFileSync(new URL("./TaskForge.UnitTests/AI/Fixtures/diagnostic-incidents.json", import.meta.url), "utf8"));
const model = { name: "fixture-model", digest: "fixture-digest" };

async function evaluate(injectErrors) {
    const server = createServer(async (request, response) => {
        let reply;
        if (request.url === "/api/version") {
            reply = { version: "fixture" };
        } else if (request.url === "/api/tags" || request.url === "/api/ps") {
            reply = { models: [model] };
        } else if (request.url === "/api/chat") {
            const chunks = [];
            for await (const chunk of request) chunks.push(chunk);
            const chat = JSON.parse(Buffer.concat(chunks));
            const fixture = fixtures.find(item => chat.messages[0].content.includes(`Selected jobId = ${item.job.jobId}.`));
            if (!fixture) {
                response.writeHead(400).end();
                return;
            }

            const message = { role: "assistant", content: "" };
            if (chat.tools?.length) {
                message.tool_calls = ["get_job", "get_attempts"].map(name => ({ function: { name, arguments: { jobId: fixture.job.jobId } } }));
            } else if (chat.messages.at(-1).content.startsWith("What outcome was recorded")) {
                message.content = '{"focus":"attempts","attemptNumber":1}';
            } else if (injectErrors) {
                message.content = {
                    "permanent-failure": '{"focus":"summary","retryCount":98}',
                    "exhausted-retries": '{"focus":"attempts","attemptNumber":1}',
                    "timeout-unknown-cause": "not JSON"
                }[fixture.name];
            } else {
                message.content = '{"focus":"summary"}';
            }
            reply = { model: model.name, message, done: true };
        } else {
            response.writeHead(404).end();
            return;
        }
        response.writeHead(200, { "content-type": "application/json" });
        response.end(JSON.stringify(reply));
    });

    await new Promise((resolve, reject) => {
        server.once("error", reject);
        server.listen(0, "127.0.0.1", resolve);
    });
    try {
        const env = { ...process.env, Ollama__BaseUrl: `http://127.0.0.1:${server.address().port}`, Ollama__Model: model.name };
        try {
            const { stdout } = await execute(process.execPath, [runner], { env, timeout: 60_000, windowsHide: true });
            return { exitCode: 0, report: JSON.parse(stdout) };
        } catch (error) {
            if (error.code !== 1 || !error.stdout) throw error;
            return { exitCode: error.code, report: JSON.parse(error.stdout) };
        }
    } finally {
        await new Promise(resolve => server.close(resolve));
    }
}

test("the evaluator passes the frozen comparison, follow-up, and untrusted-content cases", async () => {
    const { exitCode, report } = await evaluate(false);

    assert.equal(exitCode, 0);
    assert.deepEqual(report.summary, { diagnose: { passed: 7, failed: 0 }, investigate: { passed: 8, failed: 0 } });
    assert.ok(report.runs.every(run => run.passed && run.failedChecks.length === 0));
    assert.equal(report.runs.find(run => run.turns?.length === 2).turns[1].reads, 0);
});

test("the evaluator fails a plausible but wrong diagnosis even when its agent process succeeds", async () => {
    const { exitCode, report } = await evaluate(true);
    const failedAgentRun = name => report.runs.find(run => run.command === "investigate" && run.name === name);

    assert.equal(exitCode, 1);
    assert.deepEqual(report.summary, { diagnose: { passed: 7, failed: 0 }, investigate: { passed: 0, failed: 8 } });
    const earlierAttempt = failedAgentRun("exhausted-retries");
    assert.equal(earlierAttempt.exitCode, 0);
    assert.deepEqual(earlierAttempt.failedChecks, [{ check: "latest-attempt", turn: 1 }]);
    assert.ok(failedAgentRun("permanent-failure").failedChecks.some(failure => failure.check === "unsupported-model-claim"));
    assert.ok(failedAgentRun("timeout-unknown-cause").failedChecks.some(failure => failure.check === "malformed-model-answer"));
    assert.ok(report.runs.some(run => run.failedChecks.some(failure => failure.check === "child-exit-code")));
});
