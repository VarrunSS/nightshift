// Renders the Claude Code session settings that carry the guard: permission deny rules and the
// PreToolUse hook for Bash. Host mode passes them with `--settings <file>`. In sandbox mode the
// same content becomes managed settings baked into the workbench image (slices 1b and 4), which
// the agent cannot override; a `--settings` file can be overridden by project or local settings,
// which is why the adapter also passes `--setting-sources user`.

export interface SessionSettings {
  permissions: { deny: string[] };
  hooks: { PreToolUse: Array<{ matcher: string; hooks: Array<{ type: "command"; command: string }> }> };
}

/** Files the agent may not edit: its own settings, MCP config, the hooks and the repo contract. */
const PROTECTED_EDIT_GLOBS = [
  "**/.claude/settings*.json",
  "**/.mcp.json",
  "**/.git/hooks/**",
  "**/.nightshift.yml",
];

export const BASH_DENY_RULES = [
  "Bash(git commit --no-ve*)",
  "Bash(git commit * --no-ve*)",
  "Bash(git commit -n*)",
  "Bash(git push --no-ve*)",
];

/** The path as a shell would take it inside double quotes on any platform: forward slashes. */
function shellPath(path: string): string {
  return path.replace(/\\/g, "/");
}

export function renderSessionSettings(guardHookPath: string): SessionSettings {
  return {
    permissions: {
      deny: [
        ...BASH_DENY_RULES,
        // Edit(...) rules cover every file-editing tool; the CLI warns on Write(...) path rules.
        ...PROTECTED_EDIT_GLOBS.map((glob) => `Edit(${glob})`),
      ],
    },
    hooks: {
      PreToolUse: [
        {
          matcher: "Bash",
          hooks: [{ type: "command", command: `node "${shellPath(guardHookPath)}"` }],
        },
      ],
    },
  };
}

export function renderSessionSettingsJson(guardHookPath: string): string {
  return `${JSON.stringify(renderSessionSettings(guardHookPath), null, 2)}\n`;
}
