const RIGHTS = [
  ['pull', 'pull'],
  ['push', 'push'],
  ['delete', 'delete']
]

/**
 * Pull, push and delete, always in the same three places so a column of them can be scanned. A right that is
 * missing is struck through rather than left out. Screen readers hear one sentence instead.
 */
export default function Access({ pull, push, delete: del }) {
  const has = { pull, push, delete: del }
  const allowed = RIGHTS.filter(([key]) => has[key]).map(([, word]) => word)
  const label = allowed.length ? `Can ${joinWords(allowed)}` : 'No access'

  return (
    <span className="access" role="img" aria-label={label}>
      {RIGHTS.map(([key, word]) => (
        <span key={key} className={has[key] ? key : 'no'} aria-hidden="true">
          {word}
        </span>
      ))}
    </span>
  )
}

function joinWords(words) {
  if (words.length < 2) return words.join('')
  return `${words.slice(0, -1).join(', ')} and ${words[words.length - 1]}`
}
