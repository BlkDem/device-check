// Column-major 4×4 matrices (WebGPU/WGSL convention), clip depth 0..1.
export type Mat4 = Float32Array
export type Vec3 = [number, number, number]

export function identity(): Mat4 {
  const m = new Float32Array(16)
  m[0] = m[5] = m[10] = m[15] = 1
  return m
}

export function multiply(a: Mat4, b: Mat4): Mat4 {
  const o = new Float32Array(16)
  for (let c = 0; c < 4; c++)
    for (let r = 0; r < 4; r++)
      o[c * 4 + r] = a[r]! * b[c * 4]! + a[4 + r]! * b[c * 4 + 1]! + a[8 + r]! * b[c * 4 + 2]! + a[12 + r]! * b[c * 4 + 3]!
  return o
}

export function perspective(fovY: number, aspect: number, near: number, far: number): Mat4 {
  const f = 1 / Math.tan(fovY / 2)
  const m = new Float32Array(16)
  m[0] = f / aspect
  m[5] = f
  m[10] = far / (near - far)
  m[11] = -1
  m[14] = (near * far) / (near - far)
  return m
}

export function ortho(left: number, right: number, bottom: number, top: number, near: number, far: number): Mat4 {
  const m = identity()
  m[0] = 2 / (right - left)
  m[5] = 2 / (top - bottom)
  m[10] = 1 / (near - far)
  m[12] = (left + right) / (left - right)
  m[13] = (top + bottom) / (bottom - top)
  m[14] = near / (near - far)
  return m
}

const sub = (a: Vec3, b: Vec3): Vec3 => [a[0] - b[0], a[1] - b[1], a[2] - b[2]]
const cross = (a: Vec3, b: Vec3): Vec3 => [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]]
const dot = (a: Vec3, b: Vec3) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2]
export const normalize = (a: Vec3): Vec3 => {
  const l = Math.hypot(a[0], a[1], a[2]) || 1
  return [a[0] / l, a[1] / l, a[2] / l]
}

export function lookAt(eye: Vec3, target: Vec3, up: Vec3): Mat4 {
  const z = normalize(sub(eye, target))
  const x = normalize(cross(up, z))
  const y = cross(z, x)
  const m = identity()
  m[0] = x[0]; m[4] = x[1]; m[8] = x[2]
  m[1] = y[0]; m[5] = y[1]; m[9] = y[2]
  m[2] = z[0]; m[6] = z[1]; m[10] = z[2]
  m[12] = -dot(x, eye)
  m[13] = -dot(y, eye)
  m[14] = -dot(z, eye)
  return m
}

/** Rotation about a unit axis, then translation. */
export function rigid(axis: Vec3, angle: number, t: Vec3): Mat4 {
  const [x, y, z] = normalize(axis)
  const c = Math.cos(angle), s = Math.sin(angle), k = 1 - c
  const m = identity()
  m[0] = c + x * x * k; m[1] = y * x * k + z * s; m[2] = z * x * k - y * s
  m[4] = x * y * k - z * s; m[5] = c + y * y * k; m[6] = z * y * k + x * s
  m[8] = x * z * k + y * s; m[9] = y * z * k - x * s; m[10] = c + z * z * k
  m[12] = t[0]; m[13] = t[1]; m[14] = t[2]
  return m
}

/** Inverse of a rotation + translation matrix (transpose the rotation, rotate back the translation). */
export function invertRigid(m: Mat4): Mat4 {
  const o = identity()
  for (let r = 0; r < 3; r++) for (let c = 0; c < 3; c++) o[c * 4 + r] = m[r * 4 + c]!
  for (let r = 0; r < 3; r++) o[12 + r] = -(o[r]! * m[12]! + o[4 + r]! * m[13]! + o[8 + r]! * m[14]!)
  return o
}
