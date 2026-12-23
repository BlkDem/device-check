// WGSL of the GPU test: a torus covered in simulated fur strands (compute-shader physics), rendered as camera-facing
// ribbons with Kajiya–Kay highlights, shadow mapping, HDR bloom and a ray-cast grid floor. Plus the check kernels.

/** Points per strand (12 segments). */
export const POINTS = 13

const common = /* wgsl */ `
const P: u32 = ${POINTS}u;
const R_MAJOR: f32 = 1.0;
const R_MINOR: f32 = 0.36;
const FLOOR_Y: f32 = -2.2;
const TAU: f32 = 6.2831853;

struct Frame {
  viewProj: mat4x4f,
  lightViewProj: mat4x4f,
  model: mat4x4f,
  modelInv: mat4x4f,
  camPos: vec4f,      // xyz, w = time (s)
  lightDir: vec4f,    // xyz towards the light, w = dt (s)
  wind: vec4f,        // xyz wind vector, w = gust 0..1
  params: vec4f,      // x strand length, y strand width, z world size of a pixel at distance 1, w shadow amount
  counts: vec4u,      // x strands, y frame index, z flags
  camRight: vec4f,    // xyz, w = tan(fovX / 2)
  camUp: vec4f,       // xyz, w = tan(fovY / 2)
  camFwd: vec4f,
}

@group(0) @binding(0) var<uniform> F: Frame;

fn pcg(v: u32) -> u32 {
  let state = v * 747796405u + 2891336453u;
  let word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
  return (word >> 22u) ^ word;
}
fn rnd(n: u32) -> f32 { return f32(pcg(n)) * (1.0 / 4294967296.0); }

// Fibonacci lattice on the torus: u along the ring (stratified), v around the tube (golden ratio in fixed point).
fn strandUV(s: u32) -> vec2f {
  let n = max(F.counts.x, 1u);
  return vec2f((f32(s) + 0.5) / f32(n) * TAU, TAU * f32(s * 2654435769u) * (1.0 / 4294967296.0));
}

struct Strand { root: vec3f, n: vec3f, t: vec3f, b: vec3f, len: f32 }

fn strandInfo(s: u32) -> Strand {
  let uv = strandUV(s);
  let cu = cos(uv.x); let su = sin(uv.x); let cv = cos(uv.y); let sv = sin(uv.y);
  let n = vec3f(cv * cu, sv, cv * su);
  let root = vec3f(R_MAJOR * cu, 0.0, R_MAJOR * su) + n * R_MINOR;
  let t = vec3f(-su, 0.0, cu);
  let b = cross(n, t);
  let len = F.params.x * (0.7 + 0.6 * rnd(s * 7u + 3u));
  return Strand(root, n, t, b, len);
}

// Rest direction at fraction k of the strand: combed along the ring, bending more towards the tip.
fn restDir(st: Strand, s: u32, k: f32) -> vec3f {
  let wobble = (rnd(s * 11u + 5u) - 0.5) * 0.7;
  let comb = st.t * 0.6 + st.b * wobble;
  return normalize(st.n + comb * (0.12 + 0.8 * k));
}

fn toWorld(p: vec3f) -> vec3f { return (F.model * vec4f(p, 1.0)).xyz; }
`

export const simWGSL = /* wgsl */ `${common}
@group(0) @binding(1) var<storage, read_write> pos: array<vec4f>;
@group(0) @binding(2) var<storage, read_write> prev: array<vec4f>;

@compute @workgroup_size(64)
fn init(@builtin(global_invocation_id) id: vec3u) {
  let s = id.x;
  if (s >= F.counts.x) { return; }
  let st = strandInfo(s);
  let seg = st.len / f32(P - 1u);
  var p = st.root;
  for (var i = 0u; i < P; i++) {
    if (i > 0u) { p += restDir(st, s, f32(i) / f32(P - 1u)) * seg; }
    let w = vec4f(toWorld(p), 1.0);
    pos[s * P + i] = w;
    prev[s * P + i] = w;
  }
}

fn windAt(p: vec3f, k: f32) -> vec3f {
  let t = F.camPos.w;
  let base = F.wind.xyz * (0.55 + 0.45 * sin(dot(p, vec3f(1.7, 0.9, 1.3)) * 1.3 + t * 1.9));
  let turb = vec3f(sin(p.y * 3.1 + t * 2.7), sin(p.z * 2.3 + t * 3.3) * 0.6, sin(p.x * 2.9 + t * 2.1));
  return (base + turb * 0.9) * F.wind.w * (0.25 + k);
}

// Keeps strand points outside the torus body.
fn collide(pw: vec3f) -> vec3f {
  let q = (F.modelInv * vec4f(pw, 1.0)).xyz;
  let a = length(q.xz);
  let c = vec2f(a - R_MAJOR, q.y);
  let lc = length(c);
  let d = lc - (R_MINOR + 0.012);
  if (d >= 0.0) { return pw; }
  let dxz = q.xz / max(a, 1e-5);
  let cn = c / max(lc, 1e-5);
  return toWorld(q - vec3f(dxz.x * cn.x, cn.y, dxz.y * cn.x) * d);
}

// One invocation per strand: Verlet integration, pull towards the rest pose (stiff at the root, loose at the tip),
// collision with the body, then "follow the leader" segment lengths from the root out.
@compute @workgroup_size(64)
fn simulate(@builtin(global_invocation_id) id: vec3u) {
  let s = id.x;
  if (s >= F.counts.x) { return; }
  let st = strandInfo(s);
  let seg = st.len / f32(P - 1u);
  let dt = F.lightDir.w;
  let relax = dt * 60.0;
  let damping = pow(0.962, relax);
  let base = s * P;
  var rest = st.root;
  var parent = toWorld(rest);
  pos[base] = vec4f(parent, 1.0);
  prev[base] = vec4f(parent, 1.0);
  let g = vec3f(0.0, -3.2, 0.0);
  for (var i = 1u; i < P; i++) {
    let k = f32(i) / f32(P - 1u);
    rest += restDir(st, s, k) * seg;
    let restW = toWorld(rest);
    let idx = base + i;
    let p = pos[idx].xyz;
    let pp = prev[idx].xyz;
    var np = p + (p - pp) * damping + (g + windAt(p, k)) * (dt * dt);
    let stiff = mix(0.42, 0.03, sqrt(k));
    np = mix(np, restW, 1.0 - pow(1.0 - stiff, relax));
    np = collide(np);
    let d = np - parent;
    np = parent + d * (seg / max(length(d), 1e-6));
    prev[idx] = vec4f(p, 1.0);
    pos[idx] = vec4f(np, 1.0);
    parent = np;
  }
}
`

export const sceneWGSL = /* wgsl */ `${common}
@group(0) @binding(1) var<storage, read> pos: array<vec4f>;
@group(0) @binding(2) var shadowMap: texture_depth_2d;
@group(0) @binding(3) var shadowSmp: sampler_comparison;

fn shadowAt(world: vec3f) -> f32 {
  let lp = F.lightViewProj * vec4f(world, 1.0);
  let ndc = lp.xyz / lp.w;
  let uv = ndc.xy * vec2f(0.5, -0.5) + 0.5;
  if (any(uv < vec2f(0.0)) || any(uv > vec2f(1.0)) || ndc.z > 1.0) { return 1.0; }
  let texel = 1.5 / vec2f(textureDimensions(shadowMap));
  var sum = 0.0;
  for (var y = -1; y <= 1; y++) {
    for (var x = -1; x <= 1; x++) {
      sum += textureSampleCompareLevel(shadowMap, shadowSmp, uv + vec2f(f32(x), f32(y)) * texel, ndc.z - 0.004);
    }
  }
  return sum / 9.0;
}

// ---------------------------------------------------------------- fur

struct FurOut {
  @builtin(position) clip: vec4f,
  @location(0) world: vec3f,
  @location(1) tangent: vec3f,
  @location(2) k: f32,
  @location(3) @interpolate(flat) seed: u32,
  @location(4) @interpolate(flat) uv: vec2f,
}

fn pt(s: u32, i: u32) -> vec3f { return pos[s * P + i].xyz; }

// Ribbon vertex facing 'eye' (camera, or a point far along the light for the shadow map).
fn ribbon(vi: u32, s: u32, eye: vec3f, minPx: f32) -> vec4f {
  let i = min(vi / 2u, P - 1u);
  let sgn = select(-1.0, 1.0, (vi & 1u) == 1u);
  let p = pt(s, i);
  let a = pt(s, select(i - 1u, 0u, i == 0u));
  let b = pt(s, min(i + 1u, P - 1u));
  let tg = normalize(b - a + vec3f(1e-6, 0.0, 0.0));
  let k = f32(i) / f32(P - 1u);
  let toEye = eye - p;
  let dist = length(toEye);
  var side = cross(tg, toEye / dist);
  side = side / max(length(side), 1e-4);
  let w = max(F.params.y * pow(1.0 - k, 0.6), F.params.z * dist * minPx);
  return vec4f(p + side * (0.5 * w * sgn), k);
}

@vertex fn furVS(@builtin(vertex_index) vi: u32, @builtin(instance_index) s: u32) -> FurOut {
  let r = ribbon(vi, s, F.camPos.xyz, 0.85);
  let i = min(vi / 2u, P - 1u);
  let a = pt(s, select(i - 1u, 0u, i == 0u));
  let b = pt(s, min(i + 1u, P - 1u));
  var o: FurOut;
  o.clip = F.viewProj * vec4f(r.xyz, 1.0);
  o.world = r.xyz;
  o.tangent = b - a;
  o.k = r.w;
  o.seed = s;
  o.uv = strandUV(s);
  return o;
}

@vertex fn furShadowVS(@builtin(vertex_index) vi: u32, @builtin(instance_index) s: u32) -> @builtin(position) vec4f {
  let r = ribbon(vi, s, F.lightDir.xyz * 40.0, 1.6);
  return F.lightViewProj * vec4f(r.xyz, 1.0);
}

@fragment fn furFS(in: FurOut) -> @location(0) vec4f {
  // With MSAA, attributes are evaluated at the pixel centre, which can lie outside the ribbon: k and the tangent are
  // extrapolated there (k < 0 would make pow() NaN, and one NaN pixel spreads through the bloom).
  let k = clamp(in.k, 0.0, 1.0);
  let T = in.tangent / max(length(in.tangent), 1e-6);
  let L = F.lightDir.xyz;
  let V = normalize(F.camPos.xyz - in.world);
  let h = rnd(in.seed * 13u + 5u);
  // Neon tips in swirling bands around the donut: cyan ↔ magenta.
  let band = sin(in.uv.x * 3.0 + in.uv.y + sin(in.uv.y * 2.0 + in.uv.x) * 1.3);
  let tip = mix(vec3f(0.10, 0.82, 1.0), vec3f(1.0, 0.20, 0.72), smoothstep(-0.25, 0.25, band));
  var albedo = mix(vec3f(0.030, 0.018, 0.055), vec3f(0.22, 0.11, 0.40) * (0.75 + 0.5 * h), smoothstep(0.0, 0.6, k));
  albedo = mix(albedo, tip * (0.7 + 0.45 * h), smoothstep(0.55, 1.0, k));

  // Kajiya–Kay: diffuse and two specular lobes from the strand tangent.
  let tl = dot(T, L);
  let sinTL = sqrt(max(1.0 - tl * tl, 0.0));
  let th = dot(T, normalize(L + V));
  let sinTH = sqrt(max(1.0 - th * th, 0.0));
  let spec1 = pow(sinTH, 180.0);
  let spec2 = pow(sinTH, 28.0);
  let ao = mix(0.16, 1.0, pow(k, 0.75));
  let sh = mix(1.0, mix(0.3, 1.0, shadowAt(in.world)), F.params.w);
  let key = vec3f(1.0, 0.95, 0.9) * 2.4;
  var col = albedo * (key * (sinTL * 0.8 + 0.2) * sh + vec3f(0.10, 0.08, 0.16)) * ao;
  col += (vec3f(0.9) * spec1 * 0.7 + tip * spec2 * 0.5) * key * sh * ao;
  col += tip * smoothstep(0.78, 1.0, k) * (0.32 + 0.38 * h); // emissive: feeds the bloom
  return vec4f(col, 1.0);
}

// ---------------------------------------------------------------- body

struct BodyOut { @builtin(position) clip: vec4f, @location(0) world: vec3f, @location(1) n: vec3f }

@vertex fn bodyVS(@location(0) p: vec3f, @location(1) n: vec3f) -> BodyOut {
  let w = toWorld(p);
  var o: BodyOut;
  o.clip = F.viewProj * vec4f(w, 1.0);
  o.world = w;
  o.n = (F.model * vec4f(n, 0.0)).xyz;
  return o;
}

@vertex fn bodyShadowVS(@location(0) p: vec3f, @location(1) n: vec3f) -> @builtin(position) vec4f {
  return F.lightViewProj * vec4f(toWorld(p), 1.0);
}

@fragment fn bodyFS(in: BodyOut) -> @location(0) vec4f {
  let n = normalize(in.n);
  let sh = mix(1.0, shadowAt(in.world), F.params.w);
  let c = vec3f(0.028, 0.016, 0.045) * (max(dot(n, F.lightDir.xyz), 0.0) * 2.0 * sh + 0.35);
  return vec4f(c, 1.0);
}

// ---------------------------------------------------------------- background + floor (ray cast, no depth)

struct BgOut { @builtin(position) clip: vec4f, @location(0) ndc: vec2f }

@vertex fn bgVS(@builtin(vertex_index) i: u32) -> BgOut {
  let p = vec2f(f32((i << 1u) & 2u), f32(i & 2u)) * 2.0 - 1.0;
  var o: BgOut;
  o.clip = vec4f(p, 0.0, 1.0);
  o.ndc = p;
  return o;
}

fn sky(d: vec3f) -> vec3f {
  let top = vec3f(0.006, 0.010, 0.026);
  let horizon = vec3f(0.07, 0.03, 0.11);
  var c = mix(horizon, top, clamp(d.y * 2.4, 0.0, 1.0));
  c += vec3f(0.08, 0.36, 0.48) * exp(-abs(d.y) * 30.0) * 0.35;
  return c;
}

@fragment fn bgFS(in: BgOut) -> @location(0) vec4f {
  let d = normalize(F.camFwd.xyz + F.camRight.xyz * (in.ndc.x * F.camRight.w) + F.camUp.xyz * (in.ndc.y * F.camUp.w));
  let ro = F.camPos.xyz;
  var col = sky(d);
  // fwidth needs uniform control flow: compute the floor hit everywhere, blend it in where the ray goes down.
  let t = (FLOOR_Y - ro.y) / min(d.y, -1e-4);
  let hit = ro + d * t;
  let g = hit.xz * 2.0;
  let fw = max(fwidth(g), vec2f(1e-4));
  let lines = abs(fract(g - 0.5) - 0.5) / fw;
  let line = 1.0 - min(min(lines.x, lines.y), 1.0);
  let fade = exp(-0.012 * t * t);
  let r = length(hit.xz);
  let contact = 1.0 - 0.75 * exp(-r * r * 0.9);
  let sh = mix(1.0, mix(0.35, 1.0, shadowAt(hit)), F.params.w);
  var floorCol = vec3f(0.010, 0.013, 0.022) * sh * contact;
  floorCol += vec3f(0.05, 0.55, 0.68) * line * fade * 0.55 * mix(0.4, 1.0, sh);
  floorCol += vec3f(0.30, 0.05, 0.25) * exp(-r * r * 0.25) * 0.05;
  let floorMix = smoothstep(0.0, -0.015, d.y);
  let fog = 1.0 - exp(-0.0025 * t * t);
  col = mix(col, mix(floorCol, sky(d), fog), floorMix);
  return vec4f(col, 1.0);
}
`

export const postWGSL = /* wgsl */ `
struct VOut { @builtin(position) pos: vec4f, @location(0) uv: vec2f }

@vertex fn fullscreen(@builtin(vertex_index) i: u32) -> VOut {
  let p = vec2f(f32((i << 1u) & 2u), f32(i & 2u));
  var o: VOut;
  o.pos = vec4f(p * 2.0 - 1.0, 0.0, 1.0);
  o.uv = vec2f(p.x, 1.0 - p.y);
  return o;
}

@group(0) @binding(0) var src: texture_2d<f32>;
@group(0) @binding(1) var smp: sampler;

fn tap(uv: vec2f) -> vec3f { return textureSampleLevel(src, smp, uv, 0.0).rgb; }

// 13-tap downsample (Jimenez, "Next generation post processing in Call of Duty: Advanced Warfare").
fn down13(uv: vec2f) -> vec3f {
  let t = 1.0 / vec2f(textureDimensions(src));
  let a = tap(uv + t * vec2f(-2.0, -2.0)); let b = tap(uv + t * vec2f(0.0, -2.0)); let c = tap(uv + t * vec2f(2.0, -2.0));
  let d = tap(uv + t * vec2f(-1.0, -1.0)); let e = tap(uv + t * vec2f(1.0, -1.0));
  let f = tap(uv + t * vec2f(-2.0, 0.0)); let g = tap(uv); let h = tap(uv + t * vec2f(2.0, 0.0));
  let i = tap(uv + t * vec2f(-1.0, 1.0)); let j = tap(uv + t * vec2f(1.0, 1.0));
  let k = tap(uv + t * vec2f(-2.0, 2.0)); let l = tap(uv + t * vec2f(0.0, 2.0)); let m = tap(uv + t * vec2f(2.0, 2.0));
  return (d + e + i + j) * 0.125 + (a + b + g + f) * 0.03125 + (b + c + h + g) * 0.03125 + (f + g + l + k) * 0.03125 + (g + h + m + l) * 0.03125;
}

@fragment fn prefilter(in: VOut) -> @location(0) vec4f {
  var c = down13(in.uv);
  if (any(c != c) || any(c > vec3f(60000.0))) { c = vec3f(0.0); } // never let a bad pixel spread
  let br = max(c.r, max(c.g, c.b));
  let soft = clamp(br - 0.6, 0.0, 0.8);
  let w = max(soft * soft / 3.2, br - 1.0) / max(br, 1e-4);
  return vec4f(c * w, 1.0);
}

@fragment fn downsample(in: VOut) -> @location(0) vec4f { return vec4f(down13(in.uv), 1.0); }

// 3×3 tent upsample, added onto the next larger level (additive blending).
@fragment fn upsample(in: VOut) -> @location(0) vec4f {
  let t = 1.0 / vec2f(textureDimensions(src));
  var c = tap(uv(in, t, -1.0, -1.0)) + tap(uv(in, t, 1.0, -1.0)) + tap(uv(in, t, -1.0, 1.0)) + tap(uv(in, t, 1.0, 1.0));
  c += (tap(uv(in, t, 0.0, -1.0)) + tap(uv(in, t, -1.0, 0.0)) + tap(uv(in, t, 1.0, 0.0)) + tap(uv(in, t, 0.0, 1.0))) * 2.0;
  c += tap(in.uv) * 4.0;
  return vec4f(c / 16.0, 1.0);
}
fn uv(in: VOut, t: vec2f, x: f32, y: f32) -> vec2f { return in.uv + t * vec2f(x, y); }

@group(0) @binding(2) var bloom: texture_2d<f32>;
@group(0) @binding(3) var<uniform> grain: vec4f; // x = frame index, y = bloom strength

fn aces(x: vec3f) -> vec3f {
  return clamp((x * (2.51 * x + 0.03)) / (x * (2.43 * x + 0.59) + 0.14), vec3f(0.0), vec3f(1.0));
}

fn hash3(a: u32, b: u32, c: u32) -> f32 {
  var v = a * 1973u + b * 9277u + c * 26699u;
  v = v * 747796405u + 2891336453u;
  v = ((v >> ((v >> 28u) + 4u)) ^ v) * 277803737u;
  return f32((v >> 22u) ^ v) * (1.0 / 4294967296.0);
}

@fragment fn composite(in: VOut) -> @location(0) vec4f {
  var c = textureSampleLevel(src, smp, in.uv, 0.0).rgb + textureSampleLevel(bloom, smp, in.uv, 0.0).rgb * grain.y;
  let d = in.uv - 0.5;
  c *= 1.0 - dot(d, d) * 0.85;
  c = pow(aces(c * 1.1), vec3f(1.0 / 2.2));
  c += (hash3(u32(in.pos.x), u32(in.pos.y), u32(grain.x)) - 0.5) * 0.025;
  return vec4f(c, 1.0);
}

@fragment fn present(in: VOut) -> @location(0) vec4f { return vec4f(tap(in.uv), 1.0); }
`

/** Invocations × iterations of intCheck (the CPU computes the same sum once). */
export const INT_CHECK = { invocations: 4096, iterations: 512 }

/** Check kernels: hash of the check picture and of the simulated strands, and an integer chain compared with the CPU. */
export const checkWGSL = /* wgsl */ `
fn pcg(v: u32) -> u32 {
  let state = v * 747796405u + 2891336453u;
  let word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
  return (word >> 22u) ^ word;
}

@group(0) @binding(0) var checkTex: texture_2d<f32>;
@group(0) @binding(1) var<storage, read_write> sums: array<atomic<u32>, 4>;
@group(0) @binding(2) var<storage, read> checkPos: array<vec4f>;

// Sums are order-independent (addition mod 2^32), so a healthy GPU gets the same value on every run.
@compute @workgroup_size(16, 16)
fn hashImage(@builtin(global_invocation_id) id: vec3u) {
  let dims = textureDimensions(checkTex);
  if (id.x >= dims.x || id.y >= dims.y) { return; }
  let c = textureLoad(checkTex, id.xy, 0);
  let i = id.y * dims.x + id.x;
  let h = pcg(bitcast<u32>(c.r) ^ pcg(bitcast<u32>(c.g) + i) ^ (bitcast<u32>(c.b) * 3u));
  atomicAdd(&sums[0], h * (2u * i + 1u));
}

@compute @workgroup_size(64)
fn hashSim(@builtin(global_invocation_id) id: vec3u) {
  if (id.x >= arrayLength(&checkPos)) { return; }
  let p = checkPos[id.x];
  atomicAdd(&sums[1], pcg(bitcast<u32>(p.x) ^ pcg(bitcast<u32>(p.y) ^ pcg(bitcast<u32>(p.z) + id.x))));
}

@compute @workgroup_size(64)
fn intCheck(@builtin(global_invocation_id) id: vec3u) {
  var x = id.x * 2654435761u + 1u;
  for (var i = 0u; i < ${INT_CHECK.iterations}u; i++) { x = pcg(x ^ i); }
  atomicAdd(&sums[2], x);
}
`

