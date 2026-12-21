import assert from 'node:assert/strict';
import * as path from 'node:path';
import { test } from 'node:test';

// Pins the severities the flat config (eslint.config.mjs) assigns, so a change
// to the lint toolchain cannot silently downgrade or drop a rule. Runs under the
// plain Node test runner; no `vscode` import.

interface LintMessage {
  readonly ruleId: string | null;
  readonly severity: number;
}

interface LintResult {
  readonly messages: readonly LintMessage[];
}

interface EslintInstance {
  lintText(code: string, options: { filePath: string }): Promise<readonly LintResult[]>;
}

interface EslintModule {
  loadESLint(options: { useFlatConfig: boolean; cwd: string }): Promise<
    new (options: { cwd: string }) => EslintInstance
  >;
}

// `dist/test` -> extension root.
const extensionRoot = path.resolve(__dirname, '..', '..');

async function lint(code: string): Promise<readonly LintMessage[]> {
  // eslint 8.57 ships no type declarations, so it is loaded structurally.
  // eslint-disable-next-line @typescript-eslint/no-require-imports
  const { loadESLint } = require('eslint') as EslintModule;
  const Eslint = await loadESLint({ useFlatConfig: true, cwd: extensionRoot });
  const results = await new Eslint({ cwd: extensionRoot }).lintText(code, {
    filePath: 'src/probe.ts',
  });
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
