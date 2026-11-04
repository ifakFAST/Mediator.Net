// Placeholder templating for GeoJSON data: ${expr} in string values is replaced by the result of evaluating expr.
//
// Supported expressions (evaluated by a small parser, no JavaScript eval):
//   names            rain                     (value from the placeholder values dictionary)
//   literals         1.5, 'text', "text", true, false, null
//   function calls   colorMap(rain)
//   operators        ?:  ||  &&  == != (=== !==)  < <= > >=  ??  !  unary -  ( )
// Example: ${colorMap(rain) == '#000000' ? 0.0 : 0.6}
// Default operator: a ?? b yields b if a is null or cannot be resolved (missing value name or unknown function),
// e.g. ${colorMap(rain) ?? '#cccccc'}. Unlike in JavaScript, ?? binds tighter than comparisons: rain ?? 0 > 5 means (rain ?? 0) > 5.
// Note: an expression must not contain the character '}'.

export type PlaceholderFunction = (...args: unknown[]) => unknown

type ExprNode =
  | { kind: 'literal'; value: unknown }
  | { kind: 'name'; name: string }
  | { kind: 'call'; name: string; args: ExprNode[] }
  | { kind: 'unary'; op: string; operand: ExprNode }
  | { kind: 'binary'; op: string; left: ExprNode; right: ExprNode }
  | { kind: 'conditional'; test: ExprNode; whenTrue: ExprNode; whenFalse: ExprNode }

type Token = { type: 'number'; value: number } | { type: 'string'; value: string } | { type: 'ident'; value: string } | { type: 'op'; value: string }

// Thrown during evaluation when a name or function is not available, so that the placeholder is left unchanged
class UnresolvedPlaceholder extends Error {}

const placeholderRegex = /\$\{([^}]+)\}/g
const singlePlaceholderRegex = /^\$\{([^}]+)\}$/
const numberRegex = /^(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?/
const identRegex = /^[A-Za-z_]\w*/
const operators = ['===', '!==', '==', '!=', '<=', '>=', '&&', '||', '??', '<', '>', '!', '-', '?', ':', '(', ')', ',']

function tokenize(expr: string): Token[] {
  const tokens: Token[] = []
  let pos = 0
  while (pos < expr.length) {
    const c = expr[pos]
    if (/\s/.test(c)) {
      pos++
      continue
    }
    const rest = expr.slice(pos)
    const num = rest.match(numberRegex)
    if (num) {
      tokens.push({ type: 'number', value: Number(num[0]) })
      pos += num[0].length
      continue
    }
    const ident = rest.match(identRegex)
    if (ident) {
      tokens.push({ type: 'ident', value: ident[0] })
      pos += ident[0].length
      continue
    }
    if (c === "'" || c === '"') {
      let value = ''
      pos++
      while (pos < expr.length && expr[pos] !== c) {
        if (expr[pos] === '\\' && pos + 1 < expr.length) {
          pos++
        }
        value += expr[pos]
        pos++
      }
      if (pos >= expr.length) {
        throw new SyntaxError('Unterminated string literal')
      }
      pos++
      tokens.push({ type: 'string', value })
      continue
    }
    const op = operators.find((o) => rest.startsWith(o))
    if (!op) {
      throw new SyntaxError(`Unexpected character '${c}'`)
    }
    tokens.push({ type: 'op', value: op })
    pos += op.length
  }
  return tokens
}

// Recursive descent parser, precedence from low to high: ?:  ||  &&  equality  relational  ??  unary  primary
function parse(expr: string): ExprNode {
  const tokens = tokenize(expr)
  let pos = 0

  const peekOp = (...ops: string[]): string | undefined => {
    const t = tokens[pos]
    return t?.type === 'op' && ops.includes(t.value) ? t.value : undefined
  }
  const expectOp = (op: string): void => {
    if (!peekOp(op)) {
      throw new SyntaxError(`Expected '${op}'`)
    }
    pos++
  }
  const binaryLevel = (ops: string[], next: () => ExprNode) => (): ExprNode => {
    let left = next()
    let op: string | undefined
    while ((op = peekOp(...ops))) {
      pos++
      left = { kind: 'binary', op, left, right: next() }
    }
    return left
  }

  const primary = (): ExprNode => {
    const t = tokens[pos++]
    if (!t) {
      throw new SyntaxError('Unexpected end of expression')
    }
    if (t.type === 'number' || t.type === 'string') {
      return { kind: 'literal', value: t.value }
    }
    if (t.type === 'ident') {
      if (t.value === 'true') return { kind: 'literal', value: true }
      if (t.value === 'false') return { kind: 'literal', value: false }
      if (t.value === 'null') return { kind: 'literal', value: null }
      if (peekOp('(')) {
        pos++
        const args: ExprNode[] = []
        if (!peekOp(')')) {
          args.push(conditional())
          while (peekOp(',')) {
            pos++
            args.push(conditional())
          }
        }
        expectOp(')')
        return { kind: 'call', name: t.value, args }
      }
      return { kind: 'name', name: t.value }
    }
    if (t.value === '(') {
      const inner = conditional()
      expectOp(')')
      return inner
    }
    throw new SyntaxError(`Unexpected '${t.value}'`)
  }
  const unary = (): ExprNode => {
    const op = peekOp('!', '-')
    if (op) {
      pos++
      return { kind: 'unary', op, operand: unary() }
    }
    return primary()
  }
  const nullish = binaryLevel(['??'], unary)
  const relational = binaryLevel(['<', '<=', '>', '>='], nullish)
  const equality = binaryLevel(['==', '!=', '===', '!=='], relational)
  const and = binaryLevel(['&&'], equality)
  const or = binaryLevel(['||'], and)
  const conditional = (): ExprNode => {
    const test = or()
    if (!peekOp('?')) {
      return test
    }
    pos++
    const whenTrue = conditional()
    expectOp(':')
    return { kind: 'conditional', test, whenTrue, whenFalse: conditional() }
  }

  const result = conditional()
  if (pos < tokens.length) {
    throw new SyntaxError('Unexpected trailing input')
  }
  return result
}

// Like ==, but a number and a numeric string are compared numerically, otherwise values of different type are not equal
function valuesEqual(a: unknown, b: unknown): boolean {
  if (a === b || (a == null && b == null)) {
    return true
  }
  if ((typeof a === 'number' && typeof b === 'string') || (typeof a === 'string' && typeof b === 'number')) {
    const str = (typeof a === 'string' ? a : b) as string
    return str.trim() !== '' && Number(a) === Number(b)
  }
  return false
}

function compareValues(op: string, a: unknown, b: unknown): boolean {
  const bothStrings = typeof a === 'string' && typeof b === 'string'
  const x = bothStrings ? a : Number(a)
  const y = bothStrings ? b : Number(b)
  switch (op) {
    case '<':
      return x < y
    case '<=':
      return x <= y
    case '>':
      return x > y
    default:
      return x >= y
  }
}

function evaluate(node: ExprNode, values: Record<string, unknown>, functions: Record<string, PlaceholderFunction>): unknown {
  switch (node.kind) {
    case 'literal':
      return node.value
    case 'name':
      if (!Object.hasOwn(values, node.name)) {
        throw new UnresolvedPlaceholder(node.name)
      }
      return values[node.name]
    case 'call':
      if (!Object.hasOwn(functions, node.name)) {
        throw new UnresolvedPlaceholder(node.name)
      }
      return functions[node.name](...node.args.map((arg) => evaluate(arg, values, functions)))
    case 'unary': {
      const operand = evaluate(node.operand, values, functions)
      return node.op === '!' ? !operand : -Number(operand)
    }
    case 'binary': {
      if (node.op === '??') {
        let fallbackLeft: unknown
        try {
          fallbackLeft = evaluate(node.left, values, functions)
        } catch (error) {
          if (!(error instanceof UnresolvedPlaceholder)) {
            throw error
          }
          fallbackLeft = null
        }
        return fallbackLeft ?? evaluate(node.right, values, functions)
      }
      const left = evaluate(node.left, values, functions)
      if (node.op === '&&') {
        return left ? evaluate(node.right, values, functions) : left
      }
      if (node.op === '||') {
        return left ? left : evaluate(node.right, values, functions)
      }
      const right = evaluate(node.right, values, functions)
      if (node.op === '==' || node.op === '===') {
        return valuesEqual(left, right)
      }
      if (node.op === '!=' || node.op === '!==') {
        return !valuesEqual(left, right)
      }
      return compareValues(node.op, left, right)
    }
    case 'conditional':
      return evaluate(node.test, values, functions) ? evaluate(node.whenTrue, values, functions) : evaluate(node.whenFalse, values, functions)
  }
}

// Templates typically repeat the same few expressions for every feature, so parsed expressions are cached
const parseCache = new Map<string, ExprNode | null>()

function parseCached(expr: string): ExprNode | null {
  let node = parseCache.get(expr)
  if (node === undefined) {
    try {
      node = parse(expr)
    } catch (error: any) {
      console.warn(`Invalid placeholder expression '${expr}': ${error.message}`)
      node = null
    }
    if (parseCache.size >= 1000) {
      parseCache.clear()
    }
    parseCache.set(expr, node)
  }
  return node
}

interface PlaceholderResult {
  ok: boolean
  value?: unknown
}

function resolvePlaceholder(expr: string, values: Record<string, unknown>, functions: Record<string, PlaceholderFunction>): PlaceholderResult {
  // A value name that is not a valid identifier (e.g. containing spaces or dashes) can still be referenced directly
  const name = expr.trim()
  if (Object.hasOwn(values, name)) {
    return { ok: true, value: values[name] }
  }
  const node = parseCached(name)
  if (!node) {
    return { ok: false }
  }
  try {
    return { ok: true, value: evaluate(node, values, functions) }
  } catch (error) {
    if (error instanceof UnresolvedPlaceholder) {
      return { ok: false }
    }
    throw error
  }
}

function placeholderValueToString(value: unknown): string {
  if (value === null || value === undefined) {
    return ''
  }
  return typeof value === 'object' ? JSON.stringify(value) : String(value)
}

// Replaces ${...} placeholders in all string values (not keys) of a parsed JSON tree, modifying it in place.
// A string consisting of a single placeholder is replaced by the raw result, preserving its JSON type.
// Placeholders that cannot be resolved are left unchanged.
export function replacePlaceholders(node: any, values: Record<string, unknown>, functions: Record<string, PlaceholderFunction>): any {
  if (typeof node === 'string') {
    if (!node.includes('${')) {
      return node
    }
    const single = node.match(singlePlaceholderRegex)
    if (single) {
      const result = resolvePlaceholder(single[1], values, functions)
      if (result.ok) {
        return result.value ?? null
      }
    }
    return node.replace(placeholderRegex, (match: string, expr: string) => {
      const result = resolvePlaceholder(expr, values, functions)
      return result.ok ? placeholderValueToString(result.value) : match
    })
  }
  if (Array.isArray(node)) {
    for (let i = 0; i < node.length; i++) {
      node[i] = replacePlaceholders(node[i], values, functions)
    }
    return node
  }
  if (typeof node === 'object' && node !== null) {
    for (const key of Object.keys(node)) {
      node[key] = replacePlaceholders(node[key], values, functions)
    }
  }
  return node
}
