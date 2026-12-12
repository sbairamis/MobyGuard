import { useState } from 'react'
import Modal from '../components/Modal'

/**
 * An in-app replacement for window.confirm. `await confirm({ title, message, confirmLabel })` opens a dialog and
 * resolves to true when the user confirms, false when they cancel or close it. Render `dialog` in the page.
 * Cancel has the focus, so pressing Enter by reflex does not delete anything.
 */
export function useConfirm() {
  const [request, setRequest] = useState(null)

  function confirm(options) {
    return new Promise((resolve) => setRequest({ ...options, resolve }))
  }

  function answer(confirmed) {
    request.resolve(confirmed)
    setRequest(null)
  }

  const dialog = request && (
    <Modal title={request.title} onClose={() => answer(false)}>
      <p className="modal-text">{request.message}</p>
      <div className="modal-foot">
        <button type="button" className="ghost" data-autofocus onClick={() => answer(false)}>
          Cancel
        </button>
        <button type="button" className="danger solid" onClick={() => answer(true)}>
          {request.confirmLabel}
        </button>
      </div>
    </Modal>
  )

  return [confirm, dialog]
}
