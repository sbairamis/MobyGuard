import { useEffect, useId, useRef, useState } from 'react'
import Icon from './Icon'
import { useFieldError } from './fieldError'
import {
  describePattern,
  includedBy,
  isValidRepositoryPattern,
  parseRepositoryPatterns,
  repositoryPatternsProblem
} from '../repositoryPatterns'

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
 * registry. `value` is the list of patterns. Typed text is added on Enter, a comma, the Add button or when focus
 * leaves the field, so it is never lost when the form is saved. It also searches the registry's repositories
 * listed below the field; selecting one there clears the search instead of adding it.
 */
export default function RepositoryPatternField({ value, onChange, repositories = [] }) {
  const [text, setText] = useState('')
  const inputRef = useRef(null)
  const pickerRef = useRef(null)
  const labelId = useId()
  const hintId = useId()
  const errorId = useId()
  const emptyErrorId = useId()
  const invalid = value.filter((pattern) => !isValidRepositoryPattern(pattern))
  // Saving with no repository fails the form's own check on the text box, so it shows here like any other field's
  // error; the invalid ones already have their message below.
  const problem = repositoryPatternsProblem(value)
  // Not on blur: leaving the box adds what was typed, so an empty list there is about to be filled.
  const [checkError, { onInvalid, onInput }] = useFieldError()
  const empty = value.length === 0 && Boolean(checkError)
  useEffect(() => {
    inputRef.current?.setCustomValidity(problem ?? '')
  }, [problem])
  const redundant = value
    .filter(isValidRepositoryPattern)
    .map((pattern) => [pattern, includedBy(value, pattern)])
    .filter(([, by]) => by)

  // A name finds the repositories that contain it, a pattern the ones it covers.
  const query = parseRepositoryPatterns(text).at(-1) ?? ''
  const matches = (pattern, repository) => {
    const name = repository.toLowerCase()
    return name === pattern || includedBy([pattern], name) !== null
  }
  const shown = query ? repositories.filter((r) => r.toLowerCase().includes(query) || matches(query, r)) : repositories
  const matchNothing =
    repositories.length > 0
      ? value.filter((pattern) => isValidRepositoryPattern(pattern) && !repositories.some((r) => matches(pattern, r)))
      : []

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

  const count = (n, one, many) => `${n} ${n === 1 ? one : many}`

  return (
    <div
      className="field"
      role="group"
      aria-labelledby={labelId}
      onBlur={(e) => {
        // Moving to the Add button or to the list is still choosing; only leaving the field adds what was typed.
        if (!e.currentTarget.contains(e.relatedTarget)) commit()
      }}
    >
      <span id={labelId}>Repositories</span>
      <div className="input-with-button">
        <input
          ref={inputRef}
          type="text"
          value={text}
          onChange={(e) => setText(e.target.value)}
          onKeyDown={(e) => {
            if (e.key === 'Enter' || e.key === ',') {
              e.preventDefault()
              commit()
            } else if (e.key === 'ArrowDown' && query && shown.length > 0) {
              e.preventDefault()
              pickerRef.current?.querySelector('button')?.focus()
            }
          }}
          spellCheck={false}
          aria-label="Repository or pattern to add"
          aria-describedby={[empty && emptyErrorId, invalid.length > 0 && errorId, hintId].filter(Boolean).join(' ')}
          aria-invalid={empty || invalid.length > 0}
          onInvalid={onInvalid}
          onInput={onInput}
          placeholder="e.g. team-a/api, team-a/* or *"
        />
        <button type="button" onClick={commit}>
          <Icon name="plus" size={14} /> Add
        </button>
      </div>
      {empty && (
        <span className="field-error" id={emptyErrorId}>
          {problem}
        </span>
      )}
      <span className="field-hint" id={hintId}>
        {repositories.length > 0 ? (
          <>
            Type to search the list below; Enter or a comma adds what you typed. <code>namespace/*</code> covers a
            namespace, <code>*</code> every repository.
          </>
        ) : (
          <>
            Press Enter or type a comma to add each one. Use <code>namespace/*</code> for a whole namespace, or{' '}
            <code>*</code> for every repository.
          </>
        )}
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
                <button
                  type="button"
                  aria-label={`Remove ${pattern}`}
                  title={`Remove ${pattern}`}
                  onClick={() => {
                    toggle(pattern)
                    inputRef.current?.focus()
                  }}
                >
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

      {matchNothing.length > 0 && (
        <span className="field-hint">
          {matchNothing.map((pattern, i) => (
            <span key={pattern}>
              {i > 0 && ', '}
              <code>{pattern}</code>
            </span>
          ))}{' '}
          {matchNothing.length === 1 ? 'matches' : 'match'} no repository in the registry yet. That is fine for one
          you have not pushed yet; otherwise, check the name.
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
          <div className="field-hint mb-4" aria-live="polite">
            {!query
              ? 'Repositories in the registry: select to add or remove'
              : shown.length > 0
                ? `${shown.length} of ${count(repositories.length, 'repository', 'repositories')} ${shown.length === 1 ? 'matches' : 'match'} “${query}”: select to add or remove`
                : `No repository in the registry matches “${query}”. Press Enter to add it as typed.`}
            {shown.some((r) => !value.includes(r.toLowerCase()) && includedBy(value, r.toLowerCase()))
              ? '. Dashed ones are already included by a pattern above.'
              : ''}
          </div>
          {shown.length > 0 && (
            <div className="repo-picker" role="group" aria-label="Repositories in the registry" ref={pickerRef}>
              {shown.map((repository) => {
                const name = repository.toLowerCase()
                const selected = value.includes(name)
                const by = selected ? null : includedBy(value, name)
                return (
                  <button
                    key={repository}
                    type="button"
                    className={`repo-option${selected ? ' selected' : ''}${by ? ' covered' : ''}`}
                    onMouseDown={(e) => e.preventDefault()}
                    onClick={() => {
                      if (by) return
                      toggle(repository)
                      setText('')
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
          )}
        </div>
      )}
    </div>
  )
}
