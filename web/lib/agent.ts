import type { BatteryHealthReport } from './battery'
import type { MemoryBenchmarkReport } from './benchmark'
import type { CpuLoad, CpuMode, CpuTestReport } from './cputest'
import type { DiskMode, DiskTestReport } from './disktest'
import type { SensorsSnapshot } from './sensors'
import type { StorageHealthReport } from './storage'
import type { HardwareReport, MemoryTimingsResult } from './types'

/**
 * Windows Agent link. The tray menu opens the site as `/#agent=<port>&token=<token>`:
 * the fragment never reaches any server, and the token is valid only while that agent process runs.
 */
export interface AgentLink {
  port: number
  token: string
  /** Dashboard tab to open (agent ≥ 0.7: a health notification opens "health") */
  tab?: string
}

export interface AgentStatus {
  status: 'idle' | 'scanning' | 'ready'
  agent_version: string
  schema_version: string
  last_scan: { id: string; created_at: string } | null
  /**
   * 'hardware', 'storage_health' (agent ≥ 0.2), 'memory_benchmark' (agent ≥ 0.4), 'update' (agent ≥ 0.5), 'memory_timings' (0.6),
   * 'battery_health' (0.7), 'sensors', 'cpu_sensors', 'cpu_test' (0.8), 'disk_test' (0.9)
   */
  features?: string[]
  /** Agent ≥ 0.5: newer release found by the agent's daily check; null when up to date */
  update?: AgentUpdate | null
}

export interface AgentUpdate {
  version: string
  release_url: string | null
  /** Download page for builds that cannot update themselves (portable) */
  download_url: string
  /** Installer build with a signed manifest: the agent can install it itself */
  can_install: boolean
  installing: boolean
}

/** Agent collector ids, in the order the agent reports them (report.diagnostics.collectors). */
export const AGENT_STEPS = ['system', 'cpu', 'motherboard', 'memory', 'gpu', 'storage', 'display'] as const

const STORAGE_KEY = 'dc:agent'

export function parseAgentHash(hash: string): AgentLink | null {
  const p = new URLSearchParams(hash.replace(/^#/, ''))
  const port = Number(p.get('agent'))
  const token = p.get('token') ?? ''
  if (!Number.isInteger(port) || port < 1 || port > 65535 || !/^[A-Za-z0-9_-]{20,}$/.test(token)) return null
  const tab = p.get('tab')
  return tab && /^[a-z]{1,20}$/.test(tab) ? { port, token, tab } : { port, token }
}

/** Takes the link from the URL (and removes it from the address bar), else from this tab's session. */
export function takeAgentLink(): AgentLink | null {
  const fromHash = parseAgentHash(location.hash)
  if (fromHash) {
    history.replaceState(history.state, '', location.pathname + location.search + (fromHash.tab ? `#${fromHash.tab}` : ''))
    try { sessionStorage.setItem(STORAGE_KEY, JSON.stringify({ port: fromHash.port, token: fromHash.token })) } catch {}
    return fromHash
  }
  try {
    const saved = JSON.parse(sessionStorage.getItem(STORAGE_KEY) ?? 'null')
    return saved ? parseAgentHash(new URLSearchParams({ agent: String(saved.port), token: String(saved.token) }).toString()) : null
  } catch {
    return null
  }
}

export function forgetAgentLink() {
  try { sessionStorage.removeItem(STORAGE_KEY) } catch {}
}

export class AgentError extends Error {
  constructor(public code: string, public status = 0) {
    super(code)
  }
}

async function call<T>(link: AgentLink, path: string, method: 'GET' | 'POST' = 'GET', timeoutMs = 60_000): Promise<T> {
  return (await request(link, path, method, timeoutMs)).json() as Promise<T>
}

async function request(link: AgentLink, path: string, method: 'GET' | 'POST', timeoutMs: number): Promise<Response> {
  const ctrl = new AbortController()
  const timer = setTimeout(() => ctrl.abort(), timeoutMs)
  try {
    const r = await fetch(`http://127.0.0.1:${link.port}${path}`, {
      method,
      headers: { Authorization: `Bearer ${link.token}` },
      cache: 'no-store',
      signal: ctrl.signal,
    })
    if (!r.ok) {
      const body = await r.json().catch(() => ({}))
      throw new AgentError(body?.error ?? `http_${r.status}`, r.status)
    }
    return r
  } catch (e) {
    if (e instanceof AgentError) throw e
    if (e instanceof DOMException && e.name === 'AbortError') throw new AgentError('timeout')
    throw new AgentError('unreachable') // agent closed, blocked by the browser, or wrong port
  } finally {
    clearTimeout(timer)
  }
}

export const agentStatus = (link: AgentLink) => call<AgentStatus>(link, '/api/status', 'GET', 5_000)

/** Latest agent report; with `fresh` (or when the agent has none yet) runs a new scan first. */
export async function agentReport(link: AgentLink, fresh: boolean): Promise<HardwareReport> {
  if (!fresh) {
    const s = await agentStatus(link)
    if (s.status === 'ready' && s.last_scan) return call<HardwareReport>(link, `/api/report/${s.last_scan.id}`)
  }
  // POST /api/scan joins a scan that is already running.
  const { id } = await call<{ id: string }>(link, '/api/scan', 'POST')
  return call<HardwareReport>(link, `/api/report/${id}`)
}

/** Storage health from the agent's monitor (agent ≥ 0.2; the agent caches it for 60 s). */
export const agentStorage = (link: AgentLink) => call<StorageHealthReport>(link, '/api/storage')

/** Battery health (agent ≥ 0.7): wear against the design capacity, cycles, charge state. */
export const agentBattery = (link: AgentLink) => call<BatteryHealthReport>(link, '/api/battery')

/** Runs the memory benchmark on the agent (about 10 s, joins a run in progress). */
export const agentRunMemoryBenchmark = (link: AgentLink) => call<MemoryBenchmarkReport>(link, '/api/memory/benchmark', 'POST', 120_000)

/** Last memory benchmark result of this agent run, or null if none yet. */
export async function agentLastMemoryBenchmark(link: AgentLink): Promise<MemoryBenchmarkReport | null> {
  try {
    return await call<MemoryBenchmarkReport>(link, '/api/memory/benchmark')
  } catch (e) {
    if (e instanceof AgentError && e.code === 'no_result') return null
    throw e
  }
}

/**
 * Asks the agent to install its update. The agent downloads and verifies the installer (up to a minute), answers,
 * then exits; the installer replaces it and starts the new version, which opens the dashboard again.
 */
export const agentInstallUpdate = (link: AgentLink) => call<{ status: 'installing' }>(link, '/api/update/install', 'POST', 180_000)

/**
 * Reads current memory timings (agent ≥ 0.6). The agent may show a UAC prompt on the desktop and wait for it,
 * so the timeout is long.
 */
export const agentReadMemoryTimings = (link: AgentLink) => call<MemoryTimingsResult>(link, '/api/memory/timings', 'POST', 180_000)

/** Live sensors (agent ≥ 0.8): CPU load and clocks, GPU temperature, clocks, load… */
export const agentSensors = (link: AgentLink) => call<SensorsSnapshot>(link, '/api/sensors', 'GET', 10_000)

/**
 * Starts the agent's elevated CPU sensor helper (UAC prompt on the desktop): CPU temperature and package power.
 * Status: ok | elevation_cancelled | pawnio_not_installed | unsupported_platform | elevation_unavailable | failed.
 */
export const agentEnableCpuSensors = (link: AgentLink) => call<{ status: string }>(link, '/api/sensors/cpu', 'POST', 180_000)

/** Starts a CPU test; AgentError 'already_running' (409) when one runs. */
export function agentStartCpuTest(link: AgentLink, mode: CpuMode, load?: CpuLoad, seconds?: number | null) {
  const q = new URLSearchParams({ mode })
  if (mode === 'stress' && load) q.set('load', load)
  if (mode === 'stress' && seconds) q.set('seconds', String(seconds))
  return call<CpuTestReport>(link, `/api/cpu/test?${q}`, 'POST', 30_000)
}

/** State of the current or last CPU test; the timeline from index `since`. AgentError 'no_test' when there was none. */
export const agentCpuTest = (link: AgentLink, since = 0) => call<CpuTestReport>(link, `/api/cpu/test?since=${since}`, 'GET', 10_000)

export const agentStopCpuTest = (link: AgentLink) => call<CpuTestReport>(link, '/api/cpu/test/stop', 'POST', 10_000)

/** The CPU test picture (PNG). Fetched with the token, so it is drawn from a Blob (no <img src> to the agent). */
export async function agentCpuTestImage(link: AgentLink): Promise<Blob> {
  return (await request(link, '/api/cpu/test/image', 'GET', 15_000)).blob()
}

/**
 * Starts a drive test on a volume ("C"). Errors: already_running (409); bad_mode / bad_volume / bad_size (400);
 * volume_not_ready, unsupported_volume, not_enough_space, volume_not_writable (422).
 */
export function agentStartDiskTest(link: AgentLink, volume: string, mode: DiskMode, sizeMb?: number, totalGb?: number) {
  const q = new URLSearchParams({ volume, mode })
  if (mode === 'speed' && sizeMb) q.set('size_mb', String(sizeMb))
  if (mode === 'sustained' && totalGb) q.set('total_gb', String(totalGb))
  return call<DiskTestReport>(link, `/api/disk/test?${q}`, 'POST', 60_000)
}

export const agentDiskTest = (link: AgentLink, since = 0) => call<DiskTestReport>(link, `/api/disk/test?since=${since}`, 'GET', 10_000)

export const agentStopDiskTest = (link: AgentLink) => call<DiskTestReport>(link, '/api/disk/test/stop', 'POST', 10_000)
