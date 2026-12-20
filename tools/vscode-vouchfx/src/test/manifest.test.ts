import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import { test } from 'node:test';

// Resolve paths relative to the extension root regardless of where the test is
// run from. The compiled test lives in dist/test/, so the root is two levels
// up from __dirname. (__dirname is available because the compiled output is
// CommonJS — VSCode requires a CommonJS extension entry point.)
const extensionRoot = path.resolve(__dirname, '..', '..');

function readJson(relativePath: string): unknown {
  const absolute = path.resolve(extensionRoot, relativePath);
  return JSON.parse(readFileSync(absolute, 'utf8'));
}

interface YamlValidationEntry {
  fileMatch?: string;
  url?: string;
}

interface PackageManifest {
  name?: string;
  publisher?: string;
  extensionDependencies?: string[];
  activationEvents?: string[];
  contributes?: {
    yamlValidation?: YamlValidationEntry[];
    configuration?: {
      properties?: Record<string, { type?: string; default?: unknown }>;
    };
  };
}

test('package.json parses and identifies the vouchfx extension', () => {
  const manifest = readJson('package.json') as PackageManifest;
  assert.equal(manifest.name, 'vouchfx');
  assert.equal(manifest.publisher, 'vouchfx');
});

test('manifest depends on the Red Hat YAML language server', () => {
  const manifest = readJson('package.json') as PackageManifest;
  assert.ok(
    manifest.extensionDependencies?.includes('redhat.vscode-yaml'),
    'extensionDependencies must include redhat.vscode-yaml',
  );
});

test('yamlValidation binds suite and Compose adapter files to their bundled schemas', () => {
  const manifest = readJson('package.json') as PackageManifest;
  const entries = manifest.contributes?.yamlValidation;
  assert.ok(Array.isArray(entries) && entries.length === 2, 'exactly two yamlValidation entries');
  assert.deepEqual(entries.map(({ fileMatch, url }) => ({ fileMatch, url })), [
    { fileMatch: '*.e2e.yaml', url: './src/schema/composed-schema.v1.json' },
    { fileMatch: '*.compose.yaml', url: './src/schema/compose-environment-schema.v1.json' },
  ]);
});

test('the vouchfx.schemaPath override setting is declared', () => {
  const manifest = readJson('package.json') as PackageManifest;
  const property = manifest.contributes?.configuration?.properties?.['vouchfx.schemaPath'];
  assert.ok(property, 'vouchfx.schemaPath must be declared');
  assert.equal(property.type, 'string');
  assert.equal(property.default, '');
});

test('the vouchfx.cliPath setting is declared with the vouchfx default', () => {
  const manifest = readJson('package.json') as PackageManifest;
  const property = manifest.contributes?.configuration?.properties?.['vouchfx.cliPath'];
  assert.ok(property, 'vouchfx.cliPath must be declared (Test Explorer needs it)');
  assert.equal(property.type, 'string');
  assert.equal(property.default, 'vouchfx');
});

test('activationEvents register against YAML / *.e2e.yaml', () => {
  const manifest = readJson('package.json') as PackageManifest;
  const events = manifest.activationEvents ?? [];
  assert.ok(events.includes('onLanguage:yaml'), 'should activate on the yaml language');
  assert.ok(
    events.some((event) => event.includes('*.e2e.yaml')),
    'should activate on workspaces containing *.e2e.yaml',
  );
});

test('the schema URL resolves to a file that exists, parses, and is v1', () => {
  const manifest = readJson('package.json') as PackageManifest;
  const url = manifest.contributes?.yamlValidation?.[0]?.url;
  assert.ok(url, 'yamlValidation url must be present');

  // The url is a workspace-relative path ('./src/...'); resolve it and load it.
  const schema = readJson(url) as Record<string, unknown>;
  assert.equal(
    schema['x-vouchfx-schema-version'],
    'v1',
    'the bundled schema must self-identify as the frozen v1 schema',
  );
  assert.equal(schema['$schema'], 'https://json-schema.org/draft/2020-12/schema');
  assert.ok(typeof schema['$defs'] === 'object' && schema['$defs'] !== null, 'schema has $defs');
});

test('the README states the editor is v1-only and documents the v2 modeline', () => {
  const readme = readFileSync(path.resolve(extensionRoot, 'README.md'), 'utf8');
  assert.match(readme, /editor is v1-only/, 'README must state the editor is v1-only');
  assert.match(
    readme,
    /never requests a v2\s+export/,
    'README must state the live export never requests a v2 export',
  );
  assert.match(
    readme,
    /does\s+not\s+manage\s+or\s+refresh\s+that\s+export,\s+and\s+it\s+does\s+not\s+consult\s+the\s+MCP\s+`get_schema`\s+result/,
    'README must state the extension does not manage the v2 export or consult get_schema',
  );
  assert.match(readme, /schemaVersion: v2/, 'README must show the v2 schemaVersion example');
  assert.match(readme, /telemetry: false/, 'README must show the telemetry example');
  assert.match(
    readme,
    /# yaml-language-server: \$schema=/,
    'README must show the yaml-language-server modeline',
  );

  const start = readme.indexOf('## How the schema is bound');
  assert.ok(start >= 0, 'README must have a "How the schema is bound" section');
  const next = readme.indexOf('\n## ', start + 1);
  const section = readme.slice(start, next === -1 ? undefined : next);
  assert.match(
    section,
    /x-vouchfx-schema-version: v1/,
    'the schema-binding section must state the v1 version marker',
  );
});
