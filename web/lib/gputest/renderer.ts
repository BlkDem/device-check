import { invertRigid, lookAt, multiply, normalize, ortho, perspective, rigid, type Mat4, type Vec3 } from './math'
import { INT_CHECK, POINTS, checkWGSL, postWGSL, sceneWGSL, simWGSL } from './shaders'

export type Preset = 'light' | 'medium' | 'high' | 'extreme'
export type ResolutionKey = 'window' | '1080p' | '1440p' | '4k'

/** Strand count drives most of the load; thinner strands keep the look the same as the count grows. */
export const PRESETS: Record<Preset, { strands: number; shadow: number; width: number }> = {
  light: { strands: 32_768, shadow: 1024, width: 0.009 },
  medium: { strands: 81_920, shadow: 2048, width: 0.0062 },
  high: { strands: 196_608, shadow: 2048, width: 0.0042 },
  extreme: { strands: 393_216, shadow: 4096, width: 0.0031 },
}
export const PRESET_KEYS = Object.keys(PRESETS) as Preset[]
export const RESOLUTIONS: Record<Exclude<ResolutionKey, 'window'>, [number, number]> = {
  '1080p': [1920, 1080],
  '1440p': [2560, 1440],
  '4k': [3840, 2160],
}

export interface GpuAdapterLite {
  vendor: string
  architecture: string
  description: string
  device: string
  fallback: boolean
}

export interface CheckResult {
  image: number
  sim: number
  int: number
}

const HDR: GPUTextureFormat = 'rgba16float'
const DEPTH: GPUTextureFormat = 'depth24plus'
const LDR: GPUTextureFormat = 'rgba8unorm'
const MSAA = 4
const FRAME_FLOATS = 96 // 384 bytes, see "struct Frame" in shaders.ts
const BLOOM_LEVELS = 5
const STRAND_LENGTH = 0.27
const CHECK_STRANDS = 4096
const CHECK_SIZE = 256
const CHECK_STEPS = 16
const LIGHT: Vec3 = normalize([-0.45, 0.85, 0.35])
const TS_RING = 8

interface Targets {
  w: number
  h: number
  msaa: GPUTextureView
  depth: GPUTextureView
  hdr: GPUTextureView
  ldr: GPUTextureView
  bloom: GPUTextureView[]
  textures: GPUTexture[]
  prefilterBG: GPUBindGroup
  downBG: GPUBindGroup[]
  upBG: GPUBindGroup[]
  compositeBG: GPUBindGroup
  presentBG: GPUBindGroup
}

/**
 * WebGPU renderer of the GPU test. Every frame: strand physics (compute), shadow map, main pass (4× MSAA, HDR),
 * five-level bloom and the composite into an offscreen picture at the render resolution; present() scales that
 * picture onto the canvas (once per display refresh, independent of how many frames were rendered).
 */
export class FurRenderer {
  readonly device: GPUDevice
  readonly info: GpuAdapterLite
  /** Called when the GPU device is lost (driver reset, TDR…), unless we destroyed it. */
  onLost: ((reason: string, message: string) => void) | null = null
  onError: ((message: string) => void) | null = null

  private readonly ctx: GPUCanvasContext
  private readonly canvasFormat: GPUTextureFormat
  private readonly frame = new Float32Array(FRAME_FLOATS)
  private readonly frameU32 = new Uint32Array(this.frame.buffer)
  private readonly frameBuf: GPUBuffer
  private readonly grainBuf: GPUBuffer
  private readonly linear: GPUSampler
  private readonly cmp: GPUSampler
  private readonly dummyDepth: GPUTexture

  private readonly simLayout: GPUBindGroupLayout
  private readonly sceneLayout: GPUBindGroupLayout
  private readonly checkLayout: GPUBindGroupLayout
  private readonly simInit: GPUComputePipeline
  private readonly simStep: GPUComputePipeline
  private readonly furPipe: GPURenderPipeline
  private readonly furShadowPipe: GPURenderPipeline
  private readonly bodyPipe: GPURenderPipeline
  private readonly bodyShadowPipe: GPURenderPipeline
  private readonly bgPipe: GPURenderPipeline
  private readonly prefilterPipe: GPURenderPipeline
  private readonly downPipe: GPURenderPipeline
  private readonly upPipe: GPURenderPipeline
  private readonly compositePipe: GPURenderPipeline
  private readonly presentPipe: GPURenderPipeline
  private readonly hashImagePipe: GPUComputePipeline
  private readonly hashSimPipe: GPUComputePipeline
  private readonly intCheckPipe: GPUComputePipeline

  private readonly bodyVB: GPUBuffer
  private readonly bodyIB: GPUBuffer
  private readonly bodyCount: number

  private preset: Preset = 'light'
  private strands = 0
  private posBuf: GPUBuffer | null = null
  private prevBuf: GPUBuffer | null = null
  private shadowTex: GPUTexture | null = null
  private simBG: GPUBindGroup | null = null
  private sceneBG: GPUBindGroup | null = null
  private shadowBG: GPUBindGroup | null = null
  private targets: Targets | null = null

  // check job (fixed inputs: the same picture every time on a healthy GPU)
  private readonly checkFrameBuf: GPUBuffer
  private readonly checkPos: GPUBuffer
  private readonly checkPrev: GPUBuffer
  private readonly checkSimBG: GPUBindGroup
  private readonly checkSceneBG: GPUBindGroup
  private readonly checkMsaa: GPUTexture
  private readonly checkDepth: GPUTexture
  private readonly checkTex: GPUTexture
  private readonly sums: GPUBuffer
  private readonly readback: GPUBuffer
  private readonly checkHashBG: GPUBindGroup
  private checking = false

  time = 0
  frameIndex = 0
  private spin = 0
  private destroyed = false

  // GPU timestamps: start of the physics pass → end of the composite, per frame (ring of readback buffers).
  private readonly ts: { set: GPUQuerySet; resolve: GPUBuffer; reads: GPUBuffer[]; busy: boolean[] } | null
  private gpuTimes: number[] = []

  /** GPU time of each frame finished since the last call (ms); empty without timestamp support. */
  takeGpuTimes(): number[] {
    const t = this.gpuTimes
    this.gpuTimes = []
    return t
  }

  get hasTimestamps() { return this.ts !== null }

  static async create(canvas: HTMLCanvasElement): Promise<FurRenderer> {
    const gpu = (navigator as Navigator & { gpu?: GPU }).gpu
    if (!gpu) throw new GpuTestError('no_webgpu')
    const adapter = await gpu.requestAdapter({ powerPreference: 'high-performance' })
    if (!adapter) throw new GpuTestError('no_adapter')
    const need = PRESETS.extreme.strands * POINTS * 16
    const device = await adapter.requestDevice({
      // GPU timestamps give exact frame times (1 % low); without them the runner falls back to completion intervals.
      requiredFeatures: adapter.features.has('timestamp-query') ? ['timestamp-query'] : [],
      requiredLimits: {
        maxStorageBufferBindingSize: Math.min(adapter.limits.maxStorageBufferBindingSize, Math.max(need, 134_217_728)),
        maxBufferSize: Math.min(adapter.limits.maxBufferSize, Math.max(need, 268_435_456)),
      },
    })
    const ctx = canvas.getContext('webgpu')
    if (!ctx) throw new GpuTestError('no_context')
    const info = adapter.info as GPUAdapterInfo & { isFallbackAdapter?: boolean }
    return new FurRenderer(device, ctx, gpu.getPreferredCanvasFormat(), {
      vendor: info?.vendor ?? '', architecture: info?.architecture ?? '', description: info?.description ?? '', device: info?.device ?? '',
      fallback: !!info?.isFallbackAdapter,
    })
  }

  private constructor(device: GPUDevice, ctx: GPUCanvasContext, format: GPUTextureFormat, info: GpuAdapterLite) {
    this.device = device
    this.ctx = ctx
    this.canvasFormat = format
    this.info = info
    ctx.configure({ device, format, alphaMode: 'opaque' })
    device.lost.then((l) => { if (!this.destroyed) this.onLost?.(l.reason, l.message) })
    device.addEventListener('uncapturederror', (e) => this.onError?.((e as GPUUncapturedErrorEvent).error.message))

    const d = device
    this.frameBuf = d.createBuffer({ size: FRAME_FLOATS * 4, usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.COPY_DST })
    this.grainBuf = d.createBuffer({ size: 16, usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.COPY_DST })
    this.linear = d.createSampler({ magFilter: 'linear', minFilter: 'linear', addressModeU: 'clamp-to-edge', addressModeV: 'clamp-to-edge' })
    this.cmp = d.createSampler({ compare: 'less-equal', magFilter: 'linear', minFilter: 'linear' })
    this.dummyDepth = d.createTexture({ size: [1, 1], format: 'depth32float', usage: GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.RENDER_ATTACHMENT })

    const C = GPUShaderStage.COMPUTE, V = GPUShaderStage.VERTEX, Fr = GPUShaderStage.FRAGMENT
    this.simLayout = d.createBindGroupLayout({
      entries: [
        { binding: 0, visibility: C, buffer: { type: 'uniform' } },
        { binding: 1, visibility: C, buffer: { type: 'storage' } },
        { binding: 2, visibility: C, buffer: { type: 'storage' } },
      ],
    })
    this.sceneLayout = d.createBindGroupLayout({
      entries: [
        { binding: 0, visibility: V | Fr, buffer: { type: 'uniform' } },
        { binding: 1, visibility: V, buffer: { type: 'read-only-storage' } },
        { binding: 2, visibility: Fr, texture: { sampleType: 'depth' } },
        { binding: 3, visibility: Fr, sampler: { type: 'comparison' } },
      ],
    })
    this.checkLayout = d.createBindGroupLayout({
      entries: [
        { binding: 0, visibility: C, texture: { sampleType: 'unfilterable-float' } },
        { binding: 1, visibility: C, buffer: { type: 'storage' } },
        { binding: 2, visibility: C, buffer: { type: 'read-only-storage' } },
      ],
    })

    const sim = d.createShaderModule({ code: simWGSL, label: 'sim' })
    const scene = d.createShaderModule({ code: sceneWGSL, label: 'scene' })
    const post = d.createShaderModule({ code: postWGSL, label: 'post' })
    const check = d.createShaderModule({ code: checkWGSL, label: 'check' })
    const simPL = d.createPipelineLayout({ bindGroupLayouts: [this.simLayout] })
    const scenePL = d.createPipelineLayout({ bindGroupLayouts: [this.sceneLayout] })
    const checkPL = d.createPipelineLayout({ bindGroupLayouts: [this.checkLayout] })

    this.simInit = d.createComputePipeline({ layout: simPL, compute: { module: sim, entryPoint: 'init' } })
    this.simStep = d.createComputePipeline({ layout: simPL, compute: { module: sim, entryPoint: 'simulate' } })

    const depthMain: GPUDepthStencilState = { format: DEPTH, depthWriteEnabled: true, depthCompare: 'less' }
    const ms: GPUMultisampleState = { count: MSAA }
    const bodyBuffers: GPUVertexBufferLayout[] = [{
      arrayStride: 24,
      attributes: [{ shaderLocation: 0, offset: 0, format: 'float32x3' }, { shaderLocation: 1, offset: 12, format: 'float32x3' }],
    }]
    this.furPipe = d.createRenderPipeline({
      layout: scenePL, label: 'fur',
      vertex: { module: scene, entryPoint: 'furVS' },
      fragment: { module: scene, entryPoint: 'furFS', targets: [{ format: HDR }] },
      primitive: { topology: 'triangle-strip', cullMode: 'none' },
      depthStencil: depthMain, multisample: ms,
    })
    this.bodyPipe = d.createRenderPipeline({
      layout: scenePL, label: 'body',
      vertex: { module: scene, entryPoint: 'bodyVS', buffers: bodyBuffers },
      fragment: { module: scene, entryPoint: 'bodyFS', targets: [{ format: HDR }] },
      primitive: { topology: 'triangle-list', cullMode: 'none' },
      depthStencil: depthMain, multisample: ms,
    })
    this.bgPipe = d.createRenderPipeline({
      layout: scenePL, label: 'background',
      vertex: { module: scene, entryPoint: 'bgVS' },
      fragment: { module: scene, entryPoint: 'bgFS', targets: [{ format: HDR }] },
      depthStencil: { format: DEPTH, depthWriteEnabled: false, depthCompare: 'always' }, multisample: ms,
    })
    const shadowDepth: GPUDepthStencilState = { format: 'depth32float', depthWriteEnabled: true, depthCompare: 'less', depthBias: 2, depthBiasSlopeScale: 1.5 }
    this.furShadowPipe = d.createRenderPipeline({
      layout: scenePL, label: 'fur shadow',
      vertex: { module: scene, entryPoint: 'furShadowVS' },
      primitive: { topology: 'triangle-strip', cullMode: 'none' },
      depthStencil: shadowDepth,
    })
    this.bodyShadowPipe = d.createRenderPipeline({
      layout: scenePL, label: 'body shadow',
      vertex: { module: scene, entryPoint: 'bodyShadowVS', buffers: bodyBuffers },
      primitive: { topology: 'triangle-list', cullMode: 'none' },
      depthStencil: shadowDepth,
    })

    const fs = (entryPoint: string, format: GPUTextureFormat, blend?: GPUBlendState): GPURenderPipeline => d.createRenderPipeline({
      layout: 'auto', label: entryPoint,
      vertex: { module: post, entryPoint: 'fullscreen' },
      fragment: { module: post, entryPoint, targets: [{ format, blend }] },
    })
    this.prefilterPipe = fs('prefilter', HDR)
    this.downPipe = fs('downsample', HDR)
    this.upPipe = fs('upsample', HDR, { color: { srcFactor: 'one', dstFactor: 'one', operation: 'add' }, alpha: { srcFactor: 'one', dstFactor: 'one', operation: 'add' } })
    this.compositePipe = fs('composite', LDR)
    this.presentPipe = fs('present', format)

    this.hashImagePipe = d.createComputePipeline({ layout: checkPL, compute: { module: check, entryPoint: 'hashImage' } })
    this.hashSimPipe = d.createComputePipeline({ layout: checkPL, compute: { module: check, entryPoint: 'hashSim' } })
    this.intCheckPipe = d.createComputePipeline({ layout: checkPL, compute: { module: check, entryPoint: 'intCheck' } })

    // Torus body (under the fur).
    const { vertices, indices } = torusMesh(1.0, 0.36, 96, 48)
    this.bodyVB = d.createBuffer({ size: vertices.byteLength, usage: GPUBufferUsage.VERTEX | GPUBufferUsage.COPY_DST })
    d.queue.writeBuffer(this.bodyVB, 0, vertices)
    this.bodyIB = d.createBuffer({ size: indices.byteLength, usage: GPUBufferUsage.INDEX | GPUBufferUsage.COPY_DST })
    d.queue.writeBuffer(this.bodyIB, 0, indices)
    this.bodyCount = indices.length

    // Check job: its own strands, uniforms and a small picture.
    const checkBytes = CHECK_STRANDS * POINTS * 16
    this.checkFrameBuf = d.createBuffer({ size: FRAME_FLOATS * 4, usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.COPY_DST })
    this.checkPos = d.createBuffer({ size: checkBytes, usage: GPUBufferUsage.STORAGE })
    this.checkPrev = d.createBuffer({ size: checkBytes, usage: GPUBufferUsage.STORAGE })
    this.checkSimBG = d.createBindGroup({ layout: this.simLayout, entries: [
      { binding: 0, resource: { buffer: this.checkFrameBuf } }, { binding: 1, resource: { buffer: this.checkPos } }, { binding: 2, resource: { buffer: this.checkPrev } },
    ] })
    this.checkSceneBG = d.createBindGroup({ layout: this.sceneLayout, entries: [
      { binding: 0, resource: { buffer: this.checkFrameBuf } }, { binding: 1, resource: { buffer: this.checkPos } },
      { binding: 2, resource: this.dummyDepth.createView() }, { binding: 3, resource: this.cmp },
    ] })
    this.checkMsaa = d.createTexture({ size: [CHECK_SIZE, CHECK_SIZE], format: HDR, sampleCount: MSAA, usage: GPUTextureUsage.RENDER_ATTACHMENT })
    this.checkDepth = d.createTexture({ size: [CHECK_SIZE, CHECK_SIZE], format: DEPTH, sampleCount: MSAA, usage: GPUTextureUsage.RENDER_ATTACHMENT })
    this.checkTex = d.createTexture({ size: [CHECK_SIZE, CHECK_SIZE], format: HDR, usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.TEXTURE_BINDING })
    this.sums = d.createBuffer({ size: 16, usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_SRC | GPUBufferUsage.COPY_DST })
    this.readback = d.createBuffer({ size: 16, usage: GPUBufferUsage.MAP_READ | GPUBufferUsage.COPY_DST })
    this.checkHashBG = d.createBindGroup({ layout: this.checkLayout, entries: [
      { binding: 0, resource: this.checkTex.createView() }, { binding: 1, resource: { buffer: this.sums } }, { binding: 2, resource: { buffer: this.checkPos } },
    ] })
    this.writeCheckFrame()

    this.ts = d.features.has('timestamp-query')
      ? {
          set: d.createQuerySet({ type: 'timestamp', count: TS_RING * 2 }),
          resolve: d.createBuffer({ size: TS_RING * 256, usage: GPUBufferUsage.QUERY_RESOLVE | GPUBufferUsage.COPY_SRC }),
          reads: Array.from({ length: TS_RING }, () => d.createBuffer({ size: 16, usage: GPUBufferUsage.MAP_READ | GPUBufferUsage.COPY_DST })),
          busy: new Array<boolean>(TS_RING).fill(false),
        }
      : null
  }

  get strandCount() { return this.strands }
  get currentPreset() { return this.preset }
  get size(): [number, number] { return this.targets ? [this.targets.w, this.targets.h] : [0, 0] }

  /** (Re)allocates the strands of a preset and puts them in their rest pose. */
  setPreset(p: Preset) {
    const cfg = PRESETS[p]
    if (p === this.preset && this.posBuf) return
    this.preset = p
    this.strands = cfg.strands
    this.posBuf?.destroy()
    this.prevBuf?.destroy()
    this.shadowTex?.destroy()
    const bytes = cfg.strands * POINTS * 16
    this.posBuf = this.device.createBuffer({ size: bytes, usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_SRC })
    this.prevBuf = this.device.createBuffer({ size: bytes, usage: GPUBufferUsage.STORAGE })
    this.shadowTex = this.device.createTexture({ size: [cfg.shadow, cfg.shadow], format: 'depth32float', usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.TEXTURE_BINDING })
    this.simBG = this.device.createBindGroup({ layout: this.simLayout, entries: [
      { binding: 0, resource: { buffer: this.frameBuf } }, { binding: 1, resource: { buffer: this.posBuf } }, { binding: 2, resource: { buffer: this.prevBuf } },
    ] })
    this.sceneBG = this.device.createBindGroup({ layout: this.sceneLayout, entries: [
      { binding: 0, resource: { buffer: this.frameBuf } }, { binding: 1, resource: { buffer: this.posBuf } },
      { binding: 2, resource: this.shadowTex.createView() }, { binding: 3, resource: this.cmp },
    ] })
    // The shadow pass renders into the shadow map, so its bind group points at a dummy depth texture instead.
    this.shadowBG = this.device.createBindGroup({ layout: this.sceneLayout, entries: [
      { binding: 0, resource: { buffer: this.frameBuf } }, { binding: 1, resource: { buffer: this.posBuf } },
      { binding: 2, resource: this.dummyDepth.createView() }, { binding: 3, resource: this.cmp },
    ] })
    this.writeFrame(1 / 60, this.targets?.w ?? 1280, this.targets?.h ?? 720)
    const enc = this.device.createCommandEncoder()
    const cp = enc.beginComputePass()
    cp.setPipeline(this.simInit)
    cp.setBindGroup(0, this.simBG)
    cp.dispatchWorkgroups(Math.ceil(this.strands / 64))
    cp.end()
    this.device.queue.submit([enc.finish()])
  }

  /** Render resolution (offscreen); the canvas keeps its own size. */
  resize(w: number, h: number) {
    w = Math.max(64, Math.round(w))
    h = Math.max(64, Math.round(h))
    if (this.targets && this.targets.w === w && this.targets.h === h) return
    this.targets?.textures.forEach((t) => t.destroy())
    const d = this.device
    const tex = (width: number, height: number, format: GPUTextureFormat, usage: number, sampleCount = 1) =>
      d.createTexture({ size: [Math.max(1, width), Math.max(1, height)], format, usage, sampleCount })
    const RA = GPUTextureUsage.RENDER_ATTACHMENT, TB = GPUTextureUsage.TEXTURE_BINDING
    const msaa = tex(w, h, HDR, RA, MSAA)
    const depth = tex(w, h, DEPTH, RA, MSAA)
    const hdr = tex(w, h, HDR, RA | TB)
    const ldr = tex(w, h, LDR, RA | TB)
    const bloom = Array.from({ length: BLOOM_LEVELS }, (_, i) => tex(w >> (i + 1), h >> (i + 1), HDR, RA | TB))
    const bv = bloom.map((b) => b.createView())
    const bg = (pipe: GPURenderPipeline, views: GPUTextureView[], extra: GPUBindGroupEntry[] = []) => d.createBindGroup({
      layout: pipe.getBindGroupLayout(0),
      entries: [{ binding: 0, resource: views[0]! }, { binding: 1, resource: this.linear }, ...extra],
    })
    const hdrView = hdr.createView()
    const ldrView = ldr.createView()
    this.targets = {
      w, h,
      msaa: msaa.createView(), depth: depth.createView(), hdr: hdrView, ldr: ldrView, bloom: bv,
      textures: [msaa, depth, hdr, ldr, ...bloom],
      prefilterBG: bg(this.prefilterPipe, [hdrView]),
      downBG: bv.slice(0, -1).map((v) => bg(this.downPipe, [v])),
      upBG: bv.slice(1).map((v) => bg(this.upPipe, [v])),
      compositeBG: bg(this.compositePipe, [hdrView], [{ binding: 2, resource: bv[0]! }, { binding: 3, resource: { buffer: this.grainBuf } }]),
      presentBG: bg(this.presentPipe, [ldrView]),
    }
  }

  /** Advances the animation by dt and renders one frame into the offscreen picture. */
  render(dt: number) {
    const t = this.targets
    if (!t || !this.simBG || !this.sceneBG || !this.shadowBG || !this.shadowTex) return
    this.time += dt
    this.frameIndex++
    this.writeFrame(dt, t.w, t.h)
    this.device.queue.writeBuffer(this.grainBuf, 0, new Float32Array([this.frameIndex % 4096, 0.42, 0, 0]))

    const slot = this.frameIndex % TS_RING
    const ts = this.ts && !this.ts.busy[slot] ? this.ts : null
    const enc = this.device.createCommandEncoder()
    const cp = enc.beginComputePass(ts ? { timestampWrites: { querySet: ts.set, beginningOfPassWriteIndex: slot * 2 } } : undefined)
    cp.setPipeline(this.simStep)
    cp.setBindGroup(0, this.simBG)
    cp.dispatchWorkgroups(Math.ceil(this.strands / 64))
    cp.end()

    const sp = enc.beginRenderPass({
      colorAttachments: [],
      depthStencilAttachment: { view: this.shadowTex.createView(), depthClearValue: 1, depthLoadOp: 'clear', depthStoreOp: 'store' },
    })
    sp.setBindGroup(0, this.shadowBG)
    sp.setPipeline(this.furShadowPipe)
    sp.draw(POINTS * 2, this.strands)
    sp.setPipeline(this.bodyShadowPipe)
    sp.setVertexBuffer(0, this.bodyVB)
    sp.setIndexBuffer(this.bodyIB, 'uint32')
    sp.drawIndexed(this.bodyCount)
    sp.end()

    const mp = enc.beginRenderPass({
      colorAttachments: [{ view: t.msaa, resolveTarget: t.hdr, clearValue: { r: 0, g: 0, b: 0, a: 1 }, loadOp: 'clear', storeOp: 'discard' }],
      depthStencilAttachment: { view: t.depth, depthClearValue: 1, depthLoadOp: 'clear', depthStoreOp: 'discard' },
    })
    mp.setBindGroup(0, this.sceneBG)
    mp.setPipeline(this.bgPipe)
    mp.draw(3)
    mp.setPipeline(this.bodyPipe)
    mp.setVertexBuffer(0, this.bodyVB)
    mp.setIndexBuffer(this.bodyIB, 'uint32')
    mp.drawIndexed(this.bodyCount)
    mp.setPipeline(this.furPipe)
    mp.draw(POINTS * 2, this.strands)
    mp.end()

    const pass = (view: GPUTextureView, pipe: GPURenderPipeline, bg: GPUBindGroup, load: GPULoadOp = 'clear', last = false) => {
      const p = enc.beginRenderPass({
        colorAttachments: [{ view, loadOp: load, storeOp: 'store', clearValue: { r: 0, g: 0, b: 0, a: 1 } }],
        timestampWrites: last && ts ? { querySet: ts.set, endOfPassWriteIndex: slot * 2 + 1 } : undefined,
      })
      p.setPipeline(pipe)
      p.setBindGroup(0, bg)
      p.draw(3)
      p.end()
    }
    pass(t.bloom[0]!, this.prefilterPipe, t.prefilterBG)
    for (let i = 1; i < BLOOM_LEVELS; i++) pass(t.bloom[i]!, this.downPipe, t.downBG[i - 1]!)
    for (let i = BLOOM_LEVELS - 1; i > 0; i--) pass(t.bloom[i - 1]!, this.upPipe, t.upBG[i - 1]!, 'load')
    pass(t.ldr, this.compositePipe, t.compositeBG, 'clear', true)
    if (ts) {
      enc.resolveQuerySet(ts.set, slot * 2, 2, ts.resolve, slot * 256)
      enc.copyBufferToBuffer(ts.resolve, slot * 256, ts.reads[slot]!, 0, 16)
    }
    this.device.queue.submit([enc.finish()])
    if (ts) {
      const buf = ts.reads[slot]!
      ts.busy[slot] = true
      buf.mapAsync(GPUMapMode.READ).then(() => {
        const v = new BigUint64Array(buf.getMappedRange())
        const ns = Number(v[1]! - v[0]!)
        buf.unmap()
        ts.busy[slot] = false
        if (ns > 0 && ns < 10e9) this.gpuTimes.push(ns / 1e6)
      }, () => { ts.busy[slot] = false })
    }
  }

  /** Draws the latest offscreen picture onto the canvas (scaled). */
  present() {
    const t = this.targets
    if (!t || this.destroyed) return
    const enc = this.device.createCommandEncoder()
    const p = enc.beginRenderPass({
      colorAttachments: [{ view: this.ctx.getCurrentTexture().createView(), loadOp: 'clear', storeOp: 'store', clearValue: { r: 0, g: 0, b: 0, a: 1 } }],
    })
    p.setPipeline(this.presentPipe)
    p.setBindGroup(0, t.presentBG)
    p.draw(3)
    p.end()
    this.device.queue.submit([enc.finish()])
  }

  /**
   * Check job: resets its own strands, simulates 16 steps with fixed inputs, renders them with the same shaders, hashes
   * the picture and the positions, and runs the integer chain. Null when the previous check is still being read.
   */
  async check(): Promise<CheckResult | null> {
    if (this.checking || this.destroyed) return null
    this.checking = true
    try {
      const enc = this.device.createCommandEncoder()
      const cp = enc.beginComputePass()
      cp.setBindGroup(0, this.checkSimBG)
      cp.setPipeline(this.simInit)
      cp.dispatchWorkgroups(CHECK_STRANDS / 64)
      cp.setPipeline(this.simStep)
      for (let i = 0; i < CHECK_STEPS; i++) cp.dispatchWorkgroups(CHECK_STRANDS / 64)
      cp.end()
      const rp = enc.beginRenderPass({
        colorAttachments: [{ view: this.checkMsaa.createView(), resolveTarget: this.checkTex.createView(), clearValue: { r: 0, g: 0, b: 0, a: 1 }, loadOp: 'clear', storeOp: 'discard' }],
        depthStencilAttachment: { view: this.checkDepth.createView(), depthClearValue: 1, depthLoadOp: 'clear', depthStoreOp: 'discard' },
      })
      rp.setBindGroup(0, this.checkSceneBG)
      rp.setPipeline(this.furPipe)
      rp.draw(POINTS * 2, CHECK_STRANDS)
      rp.end()
      enc.clearBuffer(this.sums)
      const hp = enc.beginComputePass()
      hp.setBindGroup(0, this.checkHashBG)
      hp.setPipeline(this.hashImagePipe)
      hp.dispatchWorkgroups(CHECK_SIZE / 16, CHECK_SIZE / 16)
      hp.setPipeline(this.hashSimPipe)
      hp.dispatchWorkgroups(CHECK_STRANDS * POINTS / 64)
      hp.setPipeline(this.intCheckPipe)
      hp.dispatchWorkgroups(INT_CHECK.invocations / 64)
      hp.end()
      enc.copyBufferToBuffer(this.sums, 0, this.readback, 0, 16)
      this.device.queue.submit([enc.finish()])
      await this.readback.mapAsync(GPUMapMode.READ)
      const v = new Uint32Array(this.readback.getMappedRange().slice(0))
      this.readback.unmap()
      return { image: v[0]!, sim: v[1]!, int: v[2]! }
    } finally {
      this.checking = false
    }
  }

  destroy() {
    if (this.destroyed) return
    this.destroyed = true
    this.device.destroy()
  }

  // ---------------------------------------------------------------- uniforms

  /** Torus orientation: tilted towards the camera, spinning around its own axis (with bursts), gently swaying. */
  private model(t: number, dt: number): Mat4 {
    const phase = (t % 10) / 10
    const burst = phase > 0.6 ? Math.sin((Math.PI * (phase - 0.6)) / 0.4) ** 2 : 0
    this.spin += (0.55 + 3.2 * burst) * dt
    const sway = rigid([0, 1, 0], 0.35 * Math.sin(t * 0.23), [0, 0.06 * Math.sin(t * 0.9), 0])
    return multiply(multiply(sway, rigid([1, 0, 0], -1.25, [0, 0, 0])), rigid([0, 1, 0], this.spin, [0, 0, 0]))
  }

  private writeFrame(dt: number, w: number, h: number) {
    const t = this.time
    const a = 0.35 + 0.18 * Math.sin(t * 0.11)
    const eye: Vec3 = [Math.sin(a) * 6.0, 1.35 + 0.15 * Math.sin(t * 0.07), Math.cos(a) * 6.0]
    const model = this.model(t, dt)
    const wind: Vec3 = [Math.cos(t * 0.13) * 1.6, 0.25, Math.sin(t * 0.13) * 1.6]
    const gust = 0.35 + 0.65 * (0.5 + 0.5 * Math.sin(t * 0.6)) * (0.5 + 0.5 * Math.sin(t * 1.7 + 1.3))
    fillFrame(this.frame, this.frameU32, {
      eye, target: [0, -0.15, 0], w, h, model, time: t, dt, wind, gust,
      width: PRESETS[this.preset].width, strands: this.strands, frameIndex: this.frameIndex, shadow: 1,
    })
    this.device.queue.writeBuffer(this.frameBuf, 0, this.frame)
  }

  /** Fixed inputs of the check job (written once). */
  private writeCheckFrame() {
    const f = new Float32Array(FRAME_FLOATS)
    fillFrame(f, new Uint32Array(f.buffer), {
      eye: [2.6, 2.2, 3.4], target: [0, 0, 0], w: CHECK_SIZE, h: CHECK_SIZE,
      model: multiply(rigid([1, 0, 0], -0.8, [0, 0, 0]), rigid([0, 1, 0], 0.3, [0, 0, 0])),
      time: 1.25, dt: 1 / 60, wind: [1.2, 0.2, 0.6], gust: 1, width: 0.012, strands: CHECK_STRANDS, frameIndex: 0, shadow: 0,
    })
    this.device.queue.writeBuffer(this.checkFrameBuf, 0, f)
  }
}

interface FrameInput {
  eye: Vec3
  target: Vec3
  w: number
  h: number
  model: Mat4
  time: number
  dt: number
  wind: Vec3
  gust: number
  width: number
  strands: number
  frameIndex: number
  shadow: number
}

function fillFrame(f: Float32Array, u: Uint32Array, x: FrameInput) {
  const fovY = (38 * Math.PI) / 180
  const aspect = x.w / x.h
  const view = lookAt(x.eye, x.target, [0, 1, 0])
  const proj = perspective(fovY, aspect, 0.1, 60)
  f.set(multiply(proj, view), 0)
  const lightView = lookAt([LIGHT[0] * 8, LIGHT[1] * 8 - 0.5, LIGHT[2] * 8], [0, -0.5, 0], [0, 1, 0])
  f.set(multiply(ortho(-3.4, 3.4, -3.4, 3.4, 1, 18), lightView), 16)
  f.set(x.model, 32)
  f.set(invertRigid(x.model), 48)
  f.set([x.eye[0], x.eye[1], x.eye[2], x.time], 64)
  f.set([LIGHT[0], LIGHT[1], LIGHT[2], x.dt], 68)
  f.set([x.wind[0], x.wind[1], x.wind[2], x.gust], 72)
  const tanY = Math.tan(fovY / 2)
  f.set([STRAND_LENGTH, x.width, (2 * tanY) / x.h, x.shadow], 76)
  u[80] = x.strands
  u[81] = x.frameIndex
  u[82] = 0
  u[83] = 0
  const fwd = normalize([x.target[0] - x.eye[0], x.target[1] - x.eye[1], x.target[2] - x.eye[2]])
  const right = normalize([fwd[1] * 0 - fwd[2] * 1, fwd[2] * 0 - fwd[0] * 0, fwd[0] * 1 - fwd[1] * 0])
  const up: Vec3 = [right[1] * fwd[2] - right[2] * fwd[1], right[2] * fwd[0] - right[0] * fwd[2], right[0] * fwd[1] - right[1] * fwd[0]]
  f.set([right[0], right[1], right[2], tanY * aspect], 84)
  f.set([up[0], up[1], up[2], tanY], 88)
  f.set([fwd[0], fwd[1], fwd[2], 0], 92)
}

function torusMesh(R: number, r: number, nu: number, nv: number) {
  const vertices = new Float32Array((nu + 1) * (nv + 1) * 6)
  let o = 0
  for (let i = 0; i <= nu; i++) {
    const u = (i / nu) * Math.PI * 2
    for (let j = 0; j <= nv; j++) {
      const v = (j / nv) * Math.PI * 2
      const n = [Math.cos(v) * Math.cos(u), Math.sin(v), Math.cos(v) * Math.sin(u)]
      vertices.set([R * Math.cos(u) + r * n[0]!, r * n[1]!, R * Math.sin(u) + r * n[2]!, n[0]!, n[1]!, n[2]!], o)
      o += 6
    }
  }
  const indices = new Uint32Array(nu * nv * 6)
  o = 0
  for (let i = 0; i < nu; i++)
    for (let j = 0; j < nv; j++) {
      const a = i * (nv + 1) + j, b = (i + 1) * (nv + 1) + j
      indices.set([a, a + 1, b, b, a + 1, b + 1], o)
      o += 6
    }
  return { vertices, indices }
}

export class GpuTestError extends Error {
  constructor(public code: 'no_webgpu' | 'no_adapter' | 'no_context' | 'device_lost') {
    super(code)
  }
}
