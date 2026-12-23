import { useEffect, useEffectEvent, useId, useRef, useState } from 'react'
import Icon from './Icon'

// Open dialogs, innermost last: keyboard handling belongs to the one on top.
const openDialogs = []

const FOCUSABLE =
  'a[href], button:not([disabled]), input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])'

/**
 * A modal dialog, labelled by its title. Escape, the close button and a click outside call `onClose`. While it is
 * open, Tab stays inside it. It takes focus when it opens (the element marked `data-autofocus`, else the dialog
 * itself) and gives it back when it closes. With `onSubmit` the dialog is a form, so Enter in a field submits it.
 * `size` is "lg" or "xl" for wider content.
 */
export default function Modal({ title, onClose, onSubmit, size, children }) {
  const titleId = useId()
  const dialogRef = useRef(null)
  const [returnFocusTo] = useState(() => document.activeElement)
  const close = useEffectEvent(() => onClose())

  useEffect(() => {
    const dialog = dialogRef.current
    openDialogs.push(dialog)
    if (!dialog.contains(document.activeElement)) {
      ;(dialog.querySelector('[data-autofocus]') || dialog).focus()
    }

    function onKeyDown(e) {
      if (openDialogs[openDialogs.length - 1] !== dialog) return
      if (e.key === 'Escape') {
        // An open note (popover) inside the dialog closes first, by itself.
        if (dialog.querySelector(':popover-open')) return
        e.preventDefault()
        close()
        return
      }
      if (e.key !== 'Tab') return

      const items = [...dialog.querySelectorAll(FOCUSABLE)]
      const first = items[0]
      const last = items[items.length - 1]
      if (!first) {
        e.preventDefault()
      } else if (e.shiftKey && (document.activeElement === first || document.activeElement === dialog)) {
        e.preventDefault()
        last.focus()
      } else if (!e.shiftKey && document.activeElement === last) {
        e.preventDefault()
        first.focus()
      }
    }

    document.addEventListener('keydown', onKeyDown)
    return () => {
      document.removeEventListener('keydown', onKeyDown)
      openDialogs.splice(openDialogs.indexOf(dialog), 1)
      if (returnFocusTo instanceof HTMLElement && returnFocusTo.isConnected) {
        returnFocusTo.focus()
      }
    }
  }, [returnFocusTo])

  const Dialog = onSubmit ? 'form' : 'div'

  return (
    <div className="modal-backdrop" onClick={onClose}>
      <Dialog
        ref={dialogRef}
        className={size ? `modal ${size}` : 'modal'}
        role="dialog"
        aria-modal="true"
        aria-labelledby={titleId}
        tabIndex={-1}
        onClick={(e) => e.stopPropagation()}
        onSubmit={onSubmit}
      >
        <div className="modal-head">
          <h2 id={titleId}>{title}</h2>
          <button type="button" className="ghost icon-btn sm" aria-label="Close" onClick={onClose}>
            <Icon name="close" size={15} />
          </button>
        </div>
        {children}
      </Dialog>
    </div>
  )
}
