import { useState } from 'react'

let announcer
let announceTimer

// One polite live region for the page reads out an error that appears when the user leaves a field. It waits a
// moment so it does not talk over the field that receives focus next.
function announce(text) {
  if (!announcer) {
    announcer = document.createElement('div')
    announcer.className = 'visually-hidden'
    announcer.setAttribute('aria-live', 'polite')
    document.body.append(announcer)
  }
  clearTimeout(announceTimer)
  announcer.textContent = ''
  announceTimer = setTimeout(() => {
    announcer.textContent = text
  }, 500)
}

// The dashboard's own short wording for the browser's checks; anything else keeps the browser's message.
function messageFor(el) {
  const v = el.validity
  if (v.customError) return el.validationMessage
  if (v.valueMissing) return el.tagName === 'SELECT' ? 'Choose one.' : 'Required.'
  if (v.tooShort) return `Use at least ${el.minLength} characters; this has ${el.value.length}.`
  if (v.tooLong) return `Use at most ${el.maxLength} characters.`
  if (v.typeMismatch && el.type === 'url') return 'Enter a full address, starting with https://.'
  if (v.badInput || v.stepMismatch) return el.type === 'number' ? 'Enter a whole number.' : el.validationMessage
  if (v.rangeUnderflow) return `Use ${el.min} or more.`
  if (v.rangeOverflow) return `Use ${el.max} or less.`
  return el.validationMessage
}

function fieldName(el) {
  return (el.labels?.[0]?.innerText || el.getAttribute('aria-label') || '').trim()
}

/**
 * Shows the browser's own form checks (required, minLength, min, type="url", setCustomValidity) as a message
 * under the field instead of the browser's bubble. A failed submit shows every field's message and moves focus to
 * the first one; afterwards a message appears when the user leaves a field they changed, and goes away as soon as
 * the value is right. Returns the message (empty when there is none) and the handlers to put on the control.
 */
export function useFieldError(controlProps = {}) {
  const [error, setError] = useState('')

  const handlers = {
    onInvalid(e) {
      controlProps.onInvalid?.(e)
      e.preventDefault()
      const el = e.currentTarget
      setError(messageFor(el))
      // Every failing field gets this event, in order; only the first takes focus. Focus waits for the message to
      // render, so a screen reader reads it with the field.
      if (el.form?.querySelector('input:invalid, select:invalid, textarea:invalid') === el) {
        const folded = el.closest('details:not([open])')
        if (folded) folded.open = true
        requestAnimationFrame(() => el.focus())
      }
    },
    onBlur(e) {
      controlProps.onBlur?.(e)
      const el = e.currentTarget
      if (el.matches(':user-invalid')) {
        if (!error) announce(`${fieldName(el)}: ${messageFor(el)}`)
        setError(messageFor(el))
      }
    },
    onInput(e) {
      controlProps.onInput?.(e)
      const el = e.currentTarget
      if (error) setError(el.validity.valid ? '' : messageFor(el))
    },
  }

  return [error, handlers]
}
