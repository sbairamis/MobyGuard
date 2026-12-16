import { useId, useState } from 'react'
import Icon from './Icon'
import { describePattern, includedBy, isValidRepositoryPattern, parseRepositoryPatterns } from '../repositoryPatterns'

/** Read-only list of patterns for table cells. */
export function PatternList({ patterns }) {
  return (
    <span className="pattern-list">
      {patterns.map((pattern) => (
        <code key={pattern} className="pattern-code" title={describePattern(pattern)}>
          {pattern}
        </code>
      ))}
      {patterns.includes('*') && <span className="muted small">every repository</span>}
    </span>
  )
}

/**
 * Picks repositories for a policy or channel: type names or patterns, or select repositories that exist in the
 * registry. `value` is the list of patterns; typed text is added on Enter, a comma, the Add button or leaving the
 * field, so it is never lost when the form is saved.
 */
export default function RepositoryPatternField({ value, onChange, repositories = [] }) {
  const [text, setText] = useState('')
  const labelId = useId()
  const hintId = useId()
  const errorId = useId()
  const invalid = value.filter((pattern) => !isValidRepositoryPattern(pattern))
  const redundant = value
    .filter(isValidRepositoryPattern)
    .map((pattern) => [pattern, includedBy(value, pattern)])
    .filter(([, by]) => by)

  function commit() {
    const items = parseRepositoryPatterns(text)
    if (items.length > 0) {
      onChange([...new Set([...value, ...items])])
    }
    setText('')
  }

  function toggle(repository) {
    const name = repository.toLowerCase()
    onChange(value.includes(name) ? value.filter((pattern) => pattern !== name) : [...value, name])
  }

  return (
    <div className="field" role="group" aria-labelledby={labelId}>
      <span id={labelId}>Repositories</span>
      <div className="input-with-button">
        <input
          type="text"
          value={text}
          onChange={(e) => setText(e.target.value)}
          onKeyDown={(e) => {
            if (e.key === 'Enter' || e.key === ',') {
              e.preventDefault()
              commit()
            }
          }}
          onBlur={commit}
          spellCheck={false}
          aria-label="Repository or pattern to add"
          aria-describedby={invalid.length > 0 ? `${hintId} ${errorId}` : hintId}
          placeholder="team-a/api, team-a/*, or *"
        />
        <button type="button" onClick={commit}>
          <Icon name="plus" size={14} /> Add
        </button>
      </div>
      <span className="field-hint" id={hintId}>
        Press Enter or type a comma to add each one. Use <code>namespace/*</code> for a whole namespace, or{' '}
        <code>*</code> for every repository.
      </span>

      {value.length > 0 && (
        <div className="chip-list mt-4">
          {value.map((pattern) => {
            const valid = isValidRepositoryPattern(pattern)
            const by = valid ? includedBy(value, pattern) : null
            return (
              <span
                key={pattern}
                className={`chip mono${valid ? '' : ' invalid'}${by ? ' redundant' : ''}`}
                title={!valid ? 'Not a repository name or pattern' : by ? `Already included by ${by}` : describePattern(pattern)}
              >
                {pattern}
                <button type="button" aria-label={`Remove ${pattern}`} title={`Remove ${pattern}`} onClick={() => toggle(pattern)}>
                  <Icon name="close" size={12} />
                </button>
              </span>
            )
          })}
        </div>
      )}

      {redundant.length > 0 && (
        <span className="field-hint">
          {redundant.map(([pattern, by], i) => (
            <span key={pattern}>
              {i > 0 && '; '}
              <code>{pattern}</code> is already included by <code>{by}</code>
            </span>
          ))}
          , so you can remove {redundant.length === 1 ? 'it' : 'them'}.
        </span>
      )}

      {invalid.length > 0 && (
        <span className="field-error" id={errorId}>
          {invalid.length === 1 ? `${invalid[0]} is not` : `${invalid.join(', ')} are not`} a repository name or
          pattern. Use lowercase letters, digits and <code>. _ - /</code>, with <code>/*</code> only at the end.
        </span>
      )}

      {repositories.length > 0 && (
        <div className="mt-4">
          <div className="field-hint mb-4">
            Repositories in the registry: select to add or remove
            {repositories.some((r) => !value.includes(r.toLowerCase()) && includedBy(value, r.toLowerCase()))
              ? '. Dashed ones are already included by a pattern above.'
              : ''}
          </div>
          <div className="repo-picker" role="group" aria-label="Repositories in the registry">
            {repositories.map((repository) => {
              const name = repository.toLowerCase()
              const selected = value.includes(name)
              const by = selected ? null : includedBy(value, name)
              return (
                <button
                  key={repository}
                  type="button"
                  className={`repo-option${selected ? ' selected' : ''}${by ? ' covered' : ''}`}
                  onClick={() => {
                    if (!by) toggle(repository)
                  }}
                  aria-pressed={selected}
                  aria-disabled={by ? 'true' : undefined}
                  title={by ? `Included by ${by}` : undefined}
                >
                  {repository}
                  {by && <span className="visually-hidden">, included by {by}</span>}
                </button>
              )
            })}
          </div>
        </div>
      )}
    </div>
  )
}
