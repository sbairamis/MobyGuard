// The rule the server applies to each pattern: "*", "namespace/*" or a lowercase repository name.
const REPOSITORY_PATTERN = /^(\*|[a-z0-9]+([._-][a-z0-9]+)*(\/[a-z0-9]+([._-][a-z0-9]+)*)*(\/\*)?)$/

/** Splits "team-a/*, ci/api" (commas, semicolons or new lines) into lowercase patterns without repeats. */
export function parseRepositoryPatterns(text) {
  const items = String(text || '')
    .split(/[,;\n\r]+/)
    .map((s) => s.trim().toLowerCase())
    .filter(Boolean)
  return [...new Set(items)]
}

export function isValidRepositoryPattern(pattern) {
  return REPOSITORY_PATTERN.test(pattern)
}

export function describePattern(pattern) {
  if (pattern === '*') return 'Every repository'
  if (pattern.endsWith('/*')) return `Every repository in ${pattern.slice(0, -2)}`
  return undefined
}

/**
 * Returns the pattern in `patterns` that already includes `repository` (a name or another pattern), or null.
 * Mirrors the server: "*" includes everything and "ns/*" includes whatever starts with "ns/".
 */
export function includedBy(patterns, repository) {
  for (const pattern of patterns) {
    if (pattern === repository || !isValidRepositoryPattern(pattern)) continue
    if (pattern === '*') return pattern
    if (pattern.endsWith('/*') && repository.startsWith(pattern.slice(0, -1))) return pattern
  }
  return null
}

/** Checks a pattern list before saving; returns an error message, or null when it can be sent. */
export function repositoryPatternsProblem(patterns) {
  if (patterns.length === 0) return 'Add at least one repository or pattern.'
  if (patterns.some((pattern) => !isValidRepositoryPattern(pattern))) {
    return 'Fix or remove the repositories that are not valid names or patterns.'
  }
  return null
}
