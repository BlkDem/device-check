import type { Field, Limitation, ScanDiagnostics } from './types'

/** MemoryBenchmarkReport v1.0 — memory bandwidth / latency test run by the Windows Agent (agent/…/Benchmarks). */
export interface MemoryBenchmarkReport {
  schema_version: '1.0'
  kind: 'memory_benchmark'
  collected_at: string
  memory_benchmark: {
    read_bytes_per_sec: Field<number>
    write_bytes_per_sec: Field<number>
    /** bytes read + bytes written per second */
    copy_bytes_per_sec: Field<number>
    latency_ns: Field<number>
    theoretical_bandwidth_bytes_per_sec: Field<number>
    read_efficiency_percent: Field<number>
    threads: Field<number>
    buffer_bytes: Field<number>
    instruction_set: Field<string>
    memory_type: Field<string>
    speed_mts: Field<number>
    channels: Field<string>
    profile: Field<string>
  }
  limitations: Limitation[]
  diagnostics: ScanDiagnostics
}

/** Decimal GB/s (10^9 B/s), the unit memory bandwidth is quoted in. */
export function toGbps(bytesPerSec: number): number {
  return Math.round(bytesPerSec / 1e8) / 10
}

/** Share of the theoretical peak, clamped to 0..100 for a bar. */
export function barPercent(value: number | null | undefined, peak: number | null | undefined): number {
  if (!value || !peak || peak <= 0) return 0
  return Math.max(0, Math.min(100, (value / peak) * 100))
}
