// The shapes /api/v1 answers with (src/Nightshift.Api/Dashboard/DashboardEndpoints.cs). Every string that came from a
// shift (a reason, the agent's summary, a transcript line, event data) is untrusted: it is only ever shown with `{{ }}`
// interpolation, which Angular renders as text.

export const SHIFT_STATES = [
  'queued',
  'running',
  'gating',
  'publishing',
  'succeeded',
  'failed',
  'skipped',
  'cancelled',
] as const;

export type ShiftState = (typeof SHIFT_STATES)[number];

/** The filter value that means every shift that has not finished. */
export const ACTIVE = 'active';

const ACTIVE_STATES: readonly string[] = ['queued', 'running', 'gating', 'publishing'];

export function isActiveState(state: string): boolean {
  return ACTIVE_STATES.includes(state);
}

export interface Shift {
  id: string;
  repo: string;
  issue: number;
  state: string;
  workbench: string;
  baseRef: string;
  baseSha: string | null;
  source: string;
  attempt: number;
  cancelRequested: boolean;
  reason: string | null;
  prUrl: string | null;
  queuedAt: string;
  finishedAt: string | null;
}

export interface ShiftPage {
  items: Shift[];
  next: string | null;
}

export interface ShiftEvent {
  id: number;
  at: string;
  kind: string;
  data: unknown;
}

export interface ChangedFile {
  path: string;
  added: number | null;
  deleted: number | null;
  binary: boolean;
}

export interface TranscriptInfo {
  available: boolean;
  lines: number;
  bytes: number;
  truncated: boolean;
}

export interface Artifacts {
  summary: string | null;
  changedFiles: ChangedFile[];
  changedFilesTotal: number;
  verdict: 'accepted' | 'refused' | null;
  verdictReasons: string[];
  prUrl: string | null;
  transcript: TranscriptInfo;
}

export interface ShiftDetail {
  shift: Shift;
  events: ShiftEvent[];
  eventsTruncated: boolean;
  artifacts: Artifacts | null;
}

export interface TranscriptPage {
  from: number;
  lines: string[];
  total: number;
  next: number | null;
  truncated: boolean;
  bytes: number;
}

export interface EnqueueResult {
  status: 'queued' | 'already_queued';
  id: string | null;
  repo?: string;
  workbench?: string;
  baseRef?: string;
  reason?: string;
}

export interface Workbench {
  name: string;
  agent: string;
  auth: string | null;
  credentials: string[];
  image: string;
  memoryBytes: number;
  cpus: number;
  pids: number;
  workspaceBytes: number;
  timeoutSeconds: number;
  internal: boolean;
  usable: boolean;
  unusableReason: string | null;
}

export interface Health {
  status: 'ok' | 'degraded';
  database: { reachable: boolean; migrationsApplied: boolean; latestMigration: string | null };
  dispatcher: { heartbeatAgeSeconds: number | null; activeShifts: number };
  queued: number;
  pausedAccounts: { name: string; until: string; reason: string | null }[];
}

/** What the stream says: a shift changed (kind is created, updated or event), or the client must refetch everything. */
export interface StreamChange {
  kind: 'change' | 'resync';
  shift?: string;
}
