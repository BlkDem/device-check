<script setup lang="ts">
/** Several series over time, each on its own scale (different units); the legend shows the latest values. */
export interface ChartSeries {
  key: string
  label: string
  color: string
  unit: string
  values: (number | null | undefined)[]
  digits?: number
  /** Fixed scale, else the series' own range. */
  min?: number
  max?: number
}

const props = defineProps<{
  x: number[]
  series: ChartSeries[]
  span?: number | null
  /** Axis labels: time (m:ss, default) or another unit (e.g. GB written). */
  xLabel?: (v: number) => string
  /** Tick step for a non-time axis. */
  xStep?: number
}>()
const { locale } = useI18n()

const W = 600, H = 150
const xmax = computed(() => Math.max(props.span ?? 0, props.x[props.x.length - 1] ?? 0, props.xLabel ? 0.001 : 10))

function range(s: ChartSeries): [number, number] {
  const v = s.values.filter((x): x is number => typeof x === 'number')
  let lo = s.min ?? (v.length ? Math.min(...v) : 0)
  let hi = s.max ?? (v.length ? Math.max(...v) : 1)
  if (hi - lo < 1e-6) { lo -= 1; hi += 1 }
  const pad = (hi - lo) * 0.12
  return [s.min ?? lo - pad, s.max ?? hi + pad]
}

const paths = computed(() => props.series.map((s) => {
  const [lo, hi] = range(s)
  let d = ''
  let pen = false
  s.values.forEach((v, i) => {
    if (typeof v !== 'number') { pen = false; return }
    const px = ((props.x[i] ?? 0) / xmax.value) * W
    const py = H - ((v - lo) / (hi - lo)) * H
    d += `${pen ? 'L' : 'M'}${px.toFixed(1)},${py.toFixed(1)}`
    pen = true
  })
  const last = [...s.values].reverse().find((v): v is number => typeof v === 'number')
  return { s, d, last }
}))

const fmt = (v: number, digits = 0) => v.toLocaleString(locale.value, { maximumFractionDigits: digits, minimumFractionDigits: digits })
const ticks = computed(() => {
  const step = props.xStep ?? (xmax.value > 1200 ? 300 : xmax.value > 300 ? 60 : xmax.value > 90 ? 30 : 10)
  const out: number[] = []
  for (let t = step; t < xmax.value; t += step) out.push(t)
  return out
})
const clock = (t: number) => (props.xLabel ? props.xLabel(t) : `${Math.floor(t / 60)}:${String(Math.round(t % 60)).padStart(2, '0')}`)
</script>

<template>
  <div class="chart">
    <ul class="legend">
      <li v-for="p in paths" :key="p.s.key"><i :style="{ background: p.s.color }" />{{ p.s.label }}
        <b class="mono">{{ p.last !== undefined ? `${fmt(p.last, p.s.digits)} ${p.s.unit}` : '—' }}</b></li>
    </ul>
    <svg :viewBox="`0 0 ${W} ${H}`" preserveAspectRatio="none" role="img" :aria-label="series.map((s) => s.label).join(', ')">
      <line v-for="t in ticks" :key="t" :x1="(t / xmax) * W" :x2="(t / xmax) * W" y1="0" :y2="H" class="grid" />
      <line x1="0" :x2="W" :y1="H / 2" :y2="H / 2" class="grid" />
      <path v-for="p in paths" :key="p.s.key" :d="p.d" :stroke="p.s.color" class="line" />
    </svg>
    <div class="axis mono"><span>{{ clock(0) }}</span><span v-for="t in ticks" :key="t" :style="{ left: `${(t / xmax) * 100}%` }">{{ clock(t) }}</span></div>
  </div>
</template>

<style scoped>
.chart { display: grid; gap: 8px; min-width: 0; }
.legend { margin: 0; padding: 0; list-style: none; display: flex; flex-wrap: wrap; gap: 6px 16px; font-size: 12px; color: var(--text-2); }
.legend li { display: inline-flex; align-items: center; gap: 6px; }
.legend i { width: 12px; height: 3px; box-shadow: 0 0 6px currentColor; }
.legend b { color: var(--text); font-weight: 600; }
svg { width: 100%; height: 150px; display: block; background: rgba(5, 8, 14, .7); box-shadow: inset 0 0 0 1px var(--border); }
.grid { stroke: rgba(25, 230, 255, .08); stroke-width: 1; vector-effect: non-scaling-stroke; }
.line { fill: none; stroke-width: 1.6; vector-effect: non-scaling-stroke; stroke-linejoin: round; filter: drop-shadow(0 0 3px rgba(25, 230, 255, .25)); }
.axis { position: relative; height: 14px; font-size: 10.5px; color: var(--text-3); }
.axis span { position: absolute; transform: translateX(-50%); }
.axis span:first-child { left: 0; transform: none; }
</style>
