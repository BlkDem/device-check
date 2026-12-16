import type { Field, Limitation } from './types'
import type { HealthAlert } from './storage'

/** BatteryHealthReport v1.0 — the Windows Agent's battery monitor (agent ≥ 0.7, GET /api/battery). */
export interface BatteryHealthReport {
  schema_version: '1.0'
  kind: 'battery_health'
  collected_at: string
  battery_health: {
    /** Empty on a desktop (limitation no_battery) */
    batteries: Battery[]
    alerts: HealthAlert[]
  }
  limitations: Limitation[]
}

export interface Battery {
  id: string
  name: Field<string>
  manufacturer: Field<string>
  /** li_ion | li_polymer | nimh | nicd | lead_acid | lithium | rechargeable_alkaline | unknown, or the raw code */
  chemistry: Field<string>
  design_capacity_mwh: Field<number>
  full_charge_capacity_mwh: Field<number>
  /** Full charge capacity as % of design (may exceed 100 for a new battery) */
  capacity_percent: Field<number>
  wear_percent: Field<number>
  cycle_count: Field<number>
  remaining_capacity_mwh: Field<number>
  charge_percent: Field<number>
  /** charging | discharging | on_ac */
  power_state: Field<string>
  /** Positive while charging, negative while discharging */
  rate_mw: Field<number>
  voltage_mv: Field<number>
  health: { status: Field<string> }
}
