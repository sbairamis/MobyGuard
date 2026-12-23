import { Children, cloneElement, useId } from 'react'
import { useFieldError } from './fieldError'

/**
 * A labelled form control: `label` above it, then `hint` and `error` below. The label names the control and nothing
 * more; the hint and error describe it (aria-describedby), so a screen reader reads the name, then the extra text.
 * `optional` adds "(optional)" to the label. The control is the only child; an id and aria-describedby it already has
 * are kept. `describedBy` adds the id of text outside the field that also describes it, such as a hint shared by two.
 * The browser's own checks on the control (required, minLength…) show as `error` too, in place of its bubble.
 */
export default function Field({ label, optional, hint, error, describedBy, className, children }) {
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
      <label htmlFor={id}>
        {label}
        {optional && <span className="field-optional"> (optional)</span>}
      </label>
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
