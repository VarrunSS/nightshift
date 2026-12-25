// The interface every agent CLI plugs in through (ADR 0004). An adapter declares the credentials
// it accepts, builds the command line, and turns the CLI's output into a transcript and an
// outcome. `claude-code` is the first; another adapter declares its own credential policy and
// the fail-closed check is written from that declaration.
import type { CredentialPolicy } from "../credentials.js";
import type { Env } from "../scrub.js";
import type { TranscriptWriter } from "../transcript.js";

export interface AgentRunRequest {
  /** The prompt, passed to the agent on stdin. */
  prompt: string;
  /** The checkout the agent works in. */
  workdir: string;
  /** The agent's environment. */
  env: Env;
  /** Where the agent's output goes. */
  transcript: TranscriptWriter;
  /** Continue the agent's earlier session, when the adapter reported one and supports it. */
  resumeSessionId?: string | undefined;
  /** Stop the agent after this long. Without it the adapter's own default applies. */
  timeoutMs?: number | undefined;
}

export interface AgentOutcome {
  /** True when the agent finished without reporting an error. */
  ok: boolean;
  /** Why it did not, in words. Never contains a credential value. */
  failure?: string | undefined;
  /** The agent's final message. Untrusted text. */
  summary?: string | undefined;
  /** The adapter's session id, for `resumeSessionId` on the next call. */
  sessionId?: string | undefined;
  /** The model the agent said it ran. Untrusted text. */
  model?: string | undefined;
  rateLimited: boolean;
  /** ISO 8601, when the agent said when the limit resets. */
  rateLimitResetsAt?: string | undefined;
}

export interface AgentAdapter {
  readonly name: string;
  readonly credentials: CredentialPolicy;
  run(request: AgentRunRequest): Promise<AgentOutcome>;
}
