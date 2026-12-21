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

async function lint(code: string, filePath = 'src/probe.ts'): Promise<readonly LintMessage[]> {
  const EslintClass = await loadESLint({ useFlatConfig: true, cwd: extensionRoot });
  const eslint = new EslintClass({ cwd: extensionRoot });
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

test('files under dist are ignored', async () => {
  const messages = await lint('const x: any = 1;\n', 'dist/probe.ts');
  assert.equal(
    messages.some((message) => message.ruleId === '@typescript-eslint/no-explicit-any'),
    false,
  );
});
