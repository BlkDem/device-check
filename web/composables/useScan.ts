import { AGENT_STEPS, agentBattery, agentInstallUpdate, agentLastMemoryBenchmark, agentReadMemoryTimings, agentReport, agentRunMemoryBenchmark, agentStatus, agentStorage, AgentError, forgetAgentLink, takeAgentLink, type AgentLink, type AgentUpdate } from '~/lib/agent'
import type { BatteryHealthReport } from '~/lib/battery'
import type { MemoryBenchmarkReport } from '~/lib/benchmark'
import { runBrowserScan, SCAN_STEPS, type StepStatus } from '~/lib/collectors'
import type { StorageHealthReport } from '~/lib/storage'
import type { HardwareReport } from '~/lib/types'

export type ScanState = 'idle' | 'scanning' | 'done' | 'error'

export interface AgentConnection {
  link: AgentLink
  version: string
  features: string[]
  update: AgentUpdate | null
}

const pending = (ids: readonly string[]) => Object.fromEntries(ids.map((s) => [s, 'pending' as StepStatus]))

/**
 * Shared scan state. "origin" tells whether the shown report is a fresh scan or a saved one.
 * When the page was opened from the Windows Agent tray menu, scans go through the agent instead of the browser.
 */
export function useScan() {
  const report = useState<HardwareReport | null>('report', () => null)
  const origin = useState<'scan' | 'saved' | null>('reportOrigin', () => null)
  const status = useState<ScanState>('scanStatus', () => 'idle')
  const agent = useState<AgentConnection | null>('agent', () => null)
  const agentLost = useState<boolean>('agentLost', () => false)
  const stepIds = computed<readonly string[]>(() => (agent.value ? AGENT_STEPS : SCAN_STEPS))
  const steps = useState<Record<string, StepStatus>>('scanSteps', () => pending(SCAN_STEPS))
  const storage = useState<StorageHealthReport | null>('storageHealth', () => null)
  const storageStatus = useState<'idle' | 'loading' | 'done' | 'error'>('storageStatus', () => 'idle')
  const battery = useState<BatteryHealthReport | null>('batteryHealth', () => null)
  const dashTab = useState<string>('dashTab', () => 'cpu') // the dashboard's active tab (pages/index.vue)
  const memBench = useState<MemoryBenchmarkReport | null>('memBench', () => null)
  const memBenchStatus = useState<'idle' | 'running' | 'done' | 'error'>('memBenchStatus', () => 'idle')
  const timingsStatus = useState<string>('timingsStatus', () => 'idle')

  /** Asks the agent to read the memory controller (UAC prompt on the desktop). Merges the result into the report. */
  async function readMemoryTimings() {
    const conn = agent.value
    if (!conn || timingsStatus.value === 'reading') return
    timingsStatus.value = 'reading'
    try {
      const r = await agentReadMemoryTimings(conn.link)
      if (r.status === 'ok' && report.value) report.value = { ...report.value, memory: { ...report.value.memory, timings: r.timings } }
      timingsStatus.value = r.status
    } catch (e) {
      console.warn('[device-check] memory timings', e)
      timingsStatus.value = 'failed'
    }
  }

  const updateStatus = useState<'idle' | 'installing' | 'error'>('updateStatus', () => 'idle')
  const updateError = useState<string | null>('updateError', () => null)

  /** Re-reads /api/status: the agent's update check runs a few seconds after it starts, and then daily. */
  async function refreshAgentStatus() {
    const conn = agent.value
    if (!conn || updateStatus.value === 'installing') return
    try {
      const s = await agentStatus(conn.link)
      agent.value = { ...conn, version: s.agent_version, features: s.features ?? conn.features, update: s.update ?? null }
    } catch {}
  }

  /** Installs the agent update (installer builds only). The agent restarts and opens a new dashboard tab. */
  async function installUpdate() {
    const conn = agent.value
    if (!conn?.update?.can_install || updateStatus.value === 'installing') return
    updateStatus.value = 'installing'
    updateError.value = null
    try {
      await agentInstallUpdate(conn.link)
      // The agent is about to exit: this tab's token dies with it, the new version opens its own tab.
      forgetAgentLink()
    } catch (e) {
      updateStatus.value = 'error'
      updateError.value = e instanceof AgentError ? e.code : 'unknown'
    }
  }

  /** Runs the agent's memory benchmark. Never started automatically: it loads every core for ~10 s. */
  async function runMemoryBenchmark() {
    const conn = agent.value
    if (!conn || memBenchStatus.value === 'running') return
    memBenchStatus.value = 'running'
    try {
      memBench.value = await agentRunMemoryBenchmark(conn.link)
      memBenchStatus.value = 'done'
    } catch (e) {
      console.warn('[device-check] memory benchmark failed', e)
      memBenchStatus.value = 'error'
    }
  }

  /** Shows a result the agent already has (e.g. after a page reload); does not start a run. */
  async function loadLastMemoryBenchmark(conn: AgentConnection) {
    if (!conn.features.includes('memory_benchmark') || memBench.value) return
    try {
      const r = await agentLastMemoryBenchmark(conn.link)
      if (r) {
        memBench.value = r
        memBenchStatus.value = 'done'
      }
    } catch {}
  }

  /** Storage health is fetched separately: it is optional and must never delay the main report. */
  async function loadStorage(conn: AgentConnection) {
    if (!conn.features.includes('storage_health')) return
    storageStatus.value = 'loading'
    try {
      storage.value = await agentStorage(conn.link)
      storageStatus.value = 'done'
    } catch (e) {
      console.warn('[device-check] storage health unavailable', e)
      storageStatus.value = 'error'
    }
  }

  /** Battery health: optional too; a failure only hides the battery card. */
  async function loadBattery(conn: AgentConnection) {
    if (!conn.features.includes('battery_health')) return
    try {
      battery.value = await agentBattery(conn.link)
    } catch (e) {
      console.warn('[device-check] battery health unavailable', e)
    }
  }

  async function scanWithAgent(conn: AgentConnection, fresh: boolean) {
    steps.value = Object.fromEntries(AGENT_STEPS.map((s) => [s, 'running' as StepStatus]))
    try {
      const r = await agentReport(conn.link, fresh)
      const byId = new Map(r.diagnostics?.collectors.map((c) => [c.id, c.status]))
      // partial = some sources failed but the category was collected
      const ok = (s: string) => ['ok', 'partial', undefined].includes(byId.get(s))
      steps.value = Object.fromEntries(AGENT_STEPS.map((s) => [s, ok(s) ? 'done' : 'error']))
      report.value = r
      origin.value = 'scan'
      status.value = 'done'
      void loadStorage(conn)
      void loadBattery(conn)
      void loadLastMemoryBenchmark(conn)
    } catch (e) {
      console.error('[device-check] agent scan failed', e)
      if (e instanceof AgentError && (e.code === 'unreachable' || e.status === 401 || e.status === 403)) {
        // Agent was closed or restarted (new token): fall back to the browser scan next time.
        agent.value = null
        agentLost.value = true
        forgetAgentLink()
        steps.value = pending(SCAN_STEPS)
      }
      status.value = 'error'
    }
  }

  async function scan() {
    if (status.value === 'scanning') return
    status.value = 'scanning'
    if (agent.value) return scanWithAgent(agent.value, true)
    steps.value = pending(SCAN_STEPS)
    try {
      report.value = await runBrowserScan((id, s) => (steps.value = { ...steps.value, [id]: s }))
      origin.value = 'scan'
      status.value = 'done'
    } catch (e) {
      console.error('[device-check] scan failed', e)
      status.value = 'error'
    }
  }

  /** Connects to the agent from the tray link (client only) and shows its latest report. */
  async function connectAgent() {
    const link = takeAgentLink()
    if (!link || agent.value) return
    // The tab from the tray link (a health notification opens "health"); the dashboard shows it once connected.
    if (link.tab) dashTab.value = link.tab
    try {
      const s = await agentStatus(link)
      agent.value = { link, version: s.agent_version, features: s.features ?? ['hardware'], update: s.update ?? null }
      agentLost.value = false
    } catch {
      forgetAgentLink()
      agentLost.value = true
      return
    }
    if (agent.value.features.includes('update') && import.meta.client) {
      setTimeout(refreshAgentStatus, 15_000)
      setInterval(refreshAgentStatus, 30 * 60_000)
    }
    if (status.value === 'scanning') return
    status.value = 'scanning'
    await scanWithAgent(agent.value, false)
  }

  function show(r: HardwareReport) {
    report.value = r
    origin.value = 'saved'
    storage.value = null // a saved hardware report has no live storage data
    battery.value = null
    memBench.value = null
    memBenchStatus.value = 'idle'
  }

  return { report, origin, status, steps, stepIds, agent, agentLost, storage, storageStatus, battery, memBench, memBenchStatus, runMemoryBenchmark,
    updateStatus, updateError, installUpdate, refreshAgentStatus, timingsStatus, readMemoryTimings, scan, show, connectAgent }
}

export function downloadJson(r: HardwareReport) {
  const blob = new Blob([JSON.stringify(r, null, 2)], { type: 'application/json' })
  const url = URL.createObjectURL(blob)
  const a = document.createElement('a')
  a.href = url
  a.download = `device-check-${r.scan.created_at.slice(0, 19).replace(/[:T]/g, '-')}.json`
  document.body.appendChild(a)
  a.click()
  a.remove()
  setTimeout(() => URL.revokeObjectURL(url), 1000)
}
