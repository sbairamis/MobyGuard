import { Children, cloneElement, useId, useState } from 'react'
import { useFieldError } from './fieldError'

/**
 * A labelled form control: `label` above it, then `hint` and `error` below. The label names the control and nothing
 * more; the hint and error describe it (aria-describedby), so a screen reader reads the name, then the extra text.
 * `optional` adds "(optional)" to the label. The control is the only child; an id and aria-describedby it already has
 * are kept. `describedBy` adds the id of text outside the field that also describes it, such as a hint shared by two.
 * The browser's own checks on the control (required, minLength…) show as `error` too, in place of its bubble.
 * `help` is a longer explanation behind a "?" button beside the label, for what most people don't need every time.
 */
export default function Field({ label, optional, hint, help, error, describedBy, className, children }) {
  const generatedId = useId()
  const control = Children.only(children)
  const [checkError, checkHandlers] = useFieldError(control.props)
  const shownError = error || checkError
  const id = control.props.id || generatedId
  const hintId = hint ? `${id}-hint` : undefined
  const errorId = shownError ? `${id}-error` : undefined
  const ariaDescribedBy =
    [control.props['aria-describedby'], describedBy, errorId, hintId].filter(Boolean).join(' ') || undefined

  return (
    <div className={className ? `field ${className}` : 'field'}>
      <div className="field-label">
        <label htmlFor={id}>
          {label}
          {optional && <span className="field-optional"> (optional)</span>}
        </label>
        {help && <HelpTip about={label}>{help}</HelpTip>}
      </div>
      {cloneElement(control, {
        id,
        'aria-describedby': ariaDescribedBy,
        'aria-invalid': Boolean(shownError),
        ...checkHandlers
      })}
      {shownError && (
        <span id={errorId} className="field-error">
          {shownError}
        </span>
      )}
      {hint && (
        <span id={hintId} className="field-hint">
          {hint}
        </span>
      )}
    </div>
  )
}

/**
 * A toggletip: a "?" button that shows `children` beside it on click, tap or Enter, and hides them again on a second
 * press, Escape or a click elsewhere (a native popover). The note follows the button in the page, so a screen reader
 * reaches it right after the button, which says whether it is open.
 */
export function HelpTip({ about, children }) {
  const id = useId()
  const [open, setOpen] = useState(false)
  // Where anchor positioning is supported the note sits under the button; elsewhere it opens in the middle.
  const anchor = `--help${id}`
  return (
    <>
      <button
        type="button"
        className="help-tip"
        popoverTarget={`${id}-help`}
        aria-label={`More about ${about}`}
        aria-expanded={open}
        style={{ anchorName: anchor }}
      >
        ?
      </button>
      <div
        id={`${id}-help`}
        popover="auto"
        role="tooltip"
        className="help-pop"
        style={{ positionAnchor: anchor }}
        onToggle={(e) => setOpen(e.newState === 'open')}
      >
        {children}
      </div>
    </>
  )
}
