import type { Field } from './types'

/** SensorsSnapshot v1.0 — live readings from the Windows Agent (GET /api/sensors, agent ≥ 0.8), about once a second. */
export interface SensorsSnapshot {
  schema_version: '1.0'
  kind: 'sensors'
  collected_at: string
  cpu: CpuSensors
  gpus: GpuSensors[]
}

export interface CpuSensors {
  load_percent: Field<number>
  clock_mhz: Field<number>
  max_clock_mhz: Field<number>
  base_clock_mhz: Field<number>
  /** unavailable with reason requires_admin / pawnio_not_installed / unsupported_platform / sensor_stopped / elevation_unavailable */
  temperature_c: Field<number>
  package_power_w: Field<number>
  threads: { index: number; load_percent: number; clock_mhz: number }[]
}

export interface GpuSensors {
  id: string
  name: Field<string>
  vendor_id: Field<string>
  load_percent: Field<number>
  temperature_c: Field<number>
  core_clock_mhz: Field<number>
  core_clock_max_mhz: Field<number>
  memory_clock_mhz: Field<number>
  memory_clock_max_mhz: Field<number>
  voltage_mv: Field<number>
  power_percent: Field<number>
  fan_rpm: Field<number>
  dedicated_used_bytes: Field<number>
  shared_used_bytes: Field<number>
}

/** Value of a field, or null when it is unavailable. */
export const val = <T>(f: Field<T> | undefined | null): T | null =>
  f && f.confidence !== 'unavailable' && f.value !== null && f.value !== undefined ? f.value : null

const VENDOR_IDS: Record<string, string> = { amd: '0x1002', ati: '0x1002', nvidia: '0x10DE', intel: '0x8086', qualcomm: '0x5143', apple: '0x106B' }

/**
 * The agent GPU that the browser's WebGPU adapter is: same PCI vendor (WebGPU names it "amd", "nvidia"…), and among
 * several of one vendor the busiest one (the test loads it). Null when nothing matches.
 */
export function matchGpu(gpus: readonly GpuSensors[], webgpuVendor: string | null | undefined): GpuSensors | null {
  const id = webgpuVendor ? VENDOR_IDS[webgpuVendor.toLowerCase()] : undefined
  const same = id ? gpus.filter((g) => val(g.vendor_id)?.toUpperCase() === id.toUpperCase()) : [...gpus]
  const pool = same.length ? same : id ? [] : [...gpus]
  if (!pool.length) return null
  return pool.reduce((a, b) => ((val(b.load_percent) ?? -1) > (val(a.load_percent) ?? -1) ? b : a))
}
