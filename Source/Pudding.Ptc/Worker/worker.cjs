'use strict'
// This bootstrap is a protocol peer, never the authority for policy, accounting or isolation.
const vm = require('node:vm')
const { stripTypeScriptTypes } = require('node:module')
const { types } = require('node:util')
const { stdin, stdout } = process
const maxFrame = 512 * 1024
const version = 2

function send(value) {
  const bytes = Buffer.from(JSON.stringify(value))
  if (bytes.length > maxFrame) throw Error('frame')
  const header = Buffer.alloc(4)
  header.writeUInt32LE(bytes.length)
  stdout.write(Buffer.concat([header, bytes]))
}

// This function is compiled in the program realm. No outer-realm object is
// returned to the program, including errors from the transport.
function install(rawNames, emit) {
  const pending = new Map()
  const tools = Object.create(null)
  const faults = new WeakMap()
  const getFault = faults.get.bind(faults)
  const setFault = faults.set.bind(faults)
  const ProgramError = Error
  const getPrototype = Object.getPrototypeOf
  const errors = new Map([
    [TypeError.prototype, 'TypeError'], [ReferenceError.prototype, 'ReferenceError'],
    [SyntaxError.prototype, 'SyntaxError'], [RangeError.prototype, 'RangeError']
  ])
  const getKind = errors.get.bind(errors)
  function fault(kind, message) {
    const error = ProgramError(message)
    setFault(error, kind)
    return error
  }
  function post(event) {
    const call = event.type === 'call'
    let kind = call ? 'InvalidArgument' : 'InvalidInspection'
    let encoded
    try {
      encoded = JSON.stringify(event, (_, v) => {
        if (v === undefined) {
          kind = call ? 'UndefinedArgument' : 'UndefinedInspection'
          throw Error('undefined')
        }
        if (typeof v === 'number' && !Number.isFinite(v)) throw Error('non-finite')
        if (['function', 'symbol', 'bigint'].includes(typeof v)) throw Error('non-JSON value')
        return v
      })
    } catch { throw fault(kind, 'non-JSON value') }
    const id = emit(encoded)
    if (!id) throw fault('SendFailed', 'send failed')
    return id
  }
  for (const name of JSON.parse(rawNames)) {
    tools[name] = (args) => new Promise((resolve, reject) => {
      const id = post({ type: 'call', name, args })
      pending.set(id, { resolve, reject })
    })
  }
  Object.defineProperties(globalThis, {
    tools: { value: Object.freeze(tools) },
    inspect: { value: (...values) => values.forEach(value => post({ type: 'inspect', value })) },
    console: { value: undefined }
  })
  function receive(raw) {
    const result = JSON.parse(raw)
    const promise = pending.get(result.seq)
    if (!promise || result.type !== 'result') throw Error('unexpected response')
    pending.delete(result.seq)
    if (result.ok) promise.resolve(result.value)
    else promise.reject(Object.assign(fault('ToolFailure', 'Tool failed'), { name: 'ToolCallError' }))
  }
  // Never read properties (including name, message or stack) on a thrown value.
  return { receive, classify: error => getFault(error) || getKind(getPrototype(error)) || 'Runtime' }
}

let peer
let settled = false
let closed = false
function finish(ok, fault = 'Runtime') {
  if (closed) return
  closed = true
  send(ok ? { type: 'finish', ok } : { type: 'finish', ok, fault })
  stdin.pause()
  stdout.end(() => process.exit(ok ? 0 : 1))
}
function fail(error) {
  const fault = peer && types.isNativeError(error) ? peer.classify(error) : 'Runtime'
  finish(false, fault)
}
function dispatch(frame) {
  if (closed || settled) return
  if (peer) return peer.receive(JSON.stringify(frame))
  if (frame.type !== 'start' || frame.version !== version) throw Error('protocol')
  const realm = vm.createContext(Object.create(null), { codeGeneration: { strings: false, wasm: false } })
  const setup = vm.runInContext('(' + install.toString() + ')', realm)
  let seq = 0
  peer = setup(JSON.stringify(frame.names), raw => {
    try {
      if (closed || settled || typeof raw !== 'string') return false
      const event = JSON.parse(raw)
      // Commit an ordinal only after serialization and emission both succeed.
      // Replies arrive on a later stdin event, after the promise is registered.
      if (event.type === 'call') {
        event.seq = seq + 1
        send(event)
        return ++seq
      }
      send(event)
      return true
    } catch { return false }
  })
  let run
  try {
    const source = stripTypeScriptTypes('(async () => {\n"use strict";\n' + frame.code + '\n})()', { mode: 'strip' })
    run = new vm.Script(source)
  } catch { return finish(false, 'Compile') }
  Promise.resolve(run.runInContext(realm)).then(() => {
    // Stop accepting calls now, but let Node report unhandled rejections from
    // this turn before committing success (e.g. a missing await on a bad call).
    settled = true
    setImmediate(() => finish(true))
  }, fail)
}

let buffer = Buffer.alloc(0)
stdin.on('data', part => {
  try {
    buffer = Buffer.concat([buffer, part])
    while (buffer.length >= 4) {
      const n = buffer.readUInt32LE()
      if (n < 2 || n > maxFrame) throw Error('invalid frame')
      if (buffer.length < n + 4) return
      const json = buffer.toString('utf8', 4, n + 4)
      buffer = buffer.subarray(n + 4)
      dispatch(JSON.parse(json))
    }
  } catch { finish(false) }
})
stdin.on('end', () => process.exit(1))
process.on('uncaughtException', fail)
process.on('unhandledRejection', fail)
if (!process.permission || process.permission.has('child') || process.permission.has('fs.write') ||
    process.permission.has('worker') || process.permission.has('addons')) process.exit(2)
const allowed = new Set(['LOCALAPPDATA', 'SYSTEMROOT', 'TEMP', 'TMP', 'USERPROFILE', 'WINDIR'])
if (Object.keys(process.env).some(k => !allowed.has(k.toUpperCase()))) process.exit(7)
try {
  require('node:child_process').spawnSync(process.execPath, ['--version'])
  process.exit(8)
} catch (error) {
  if (error.code !== 'ERR_ACCESS_DENIED') process.exit(9)
}
// The executable itself is readable by the OS loader, but not by the program.
try {
  require('node:fs').readFileSync(process.execPath)
  process.exit(3)
} catch (error) {
  if (error.code !== 'ERR_ACCESS_DENIED') process.exit(4)
}
const probe = require('node:net').connect(Number(process.argv[2]), '127.0.0.1')
probe.once('connect', () => process.exit(5))
probe.once('error', error => {
  if (error.code !== 'EACCES') {
    process.stderr.write('Network isolation unconfirmed: ' + error.code)
    process.exit(6)
  }
  // Warm the TypeScript parser and verify a disposable realm before accepting a program.
  const check = stripTypeScriptTypes('const n: number = 1; n', { mode: 'strip' })
  if (vm.runInNewContext(check, Object.create(null)) !== 1) process.exit(10)
  send({ type: 'ready', version })
})
