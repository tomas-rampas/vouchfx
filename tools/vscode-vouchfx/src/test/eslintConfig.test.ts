import assert from 'node:assert/strict';
import * as path from 'node:path';
import { test } from 'node:test';
import { loadESLint } from 'eslint';
import type { LintMessage } from 'eslint';

// Pins the severities the flat config (eslint.config.mjs) assigns, so a change
// to the lint toolchain cannot silently downgrade or drop a rule. Runs under the
// plain Node test runner; no `vscode` import.

// `dist/test` -> extension root.
const extensionRoot = path.resolve(__dirname, '..', '..');

async function createEslint() {
  const eslintClass = await loadESLint({ useFlatConfig: true, cwd: extensionRoot });
  return new eslintClass({ cwd: extensionRoot });
}

async function lint(code: string, filePath = 'src/probe.ts'): Promise<readonly LintMessage[]> {
  const eslint = await createEslint();
  const results = await eslint.lintText(code, { filePath });
  return results.flatMap((result) => result.messages);
}

function severityOf(messages: readonly LintMessage[], ruleId: string): number | undefined {
  return messages.find((message) => message.ruleId === ruleId)?.severity;
}

test('no-explicit-any is an error', async () => {
  const messages = await lint('const x: any = 1;\nexport { x };\n');
  assert.equal(severityOf(messages, '@typescript-eslint/no-explicit-any'), 2);
});

test('eqeqeq, curly and semi are warnings', async () => {
  const messages = await lint('declare const a: number;\ndeclare function c(): void;\nif (a == 1) c()\n');
  assert.equal(severityOf(messages, 'eqeqeq'), 1);
  assert.equal(severityOf(messages, 'curly'), 1);
  assert.equal(severityOf(messages, 'semi'), 1);
});

test('no-throw-literal is a warning', async () => {
  const messages = await lint("throw 'x';\n");
  assert.equal(severityOf(messages, 'no-throw-literal'), 1);
});

test('naming-convention is a warning for imports', async () => {
  const messages = await lint("import my_mod from 'x';\nexport { my_mod };\n");
  assert.equal(severityOf(messages, '@typescript-eslint/naming-convention'), 1);
});

for (const ignored of ['dist/probe.ts', 'scripts/probe.ts', 'node_modules/probe.ts', 'probe.json']) {
  test(`${ignored} is ignored`, async () => {
    const eslint = await createEslint();
    assert.equal(await eslint.isPathIgnored(ignored), true);
  });
}

test('src/probe.ts is not ignored', async () => {
  const eslint = await createEslint();
  assert.equal(await eslint.isPathIgnored('src/probe.ts'), false);
});
