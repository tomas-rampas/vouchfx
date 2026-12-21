// Minimal structural declaration for the part of `eslint` the lint-config test
// uses. eslint 8.57 ships no type declarations; declaring it here avoids both
// `any` and a new `@types` dependency.
declare module 'eslint' {
  export interface LintMessage {
    readonly ruleId: string | null;
    readonly severity: number;
  }

  interface LintResult {
    readonly messages: readonly LintMessage[];
  }

  interface EslintInstance {
    lintText(code: string, options: { filePath: string }): Promise<readonly LintResult[]>;
    isPathIgnored(filePath: string): Promise<boolean>;
  }

  type EslintClass = new (options: { cwd?: string }) => EslintInstance;

  export function loadESLint(options: { useFlatConfig: boolean; cwd?: string }): Promise<EslintClass>;
}
