import { useState } from 'react'
import { api } from '../api'
import { useApiQuery } from '../hooks/useApiQuery'
import Modal from './Modal'

// A long list of CI tags would push the buttons off the dialog; the rest are counted instead.
const SHOWN_TAGS = 12

function joinNames(names) {
  if (names.length <= 1) return names.join('')
  return `${names.slice(0, -1).join(', ')} and ${names[names.length - 1]}`
}

/**
 * Confirms deleting an image. The registry removes every tag that points to the image, so the dialog first asks
 * MobyGuard which tags those are and names them, and the button says how many go. Cancel has the focus, so
 * pressing Enter by reflex does not delete anything.
 */
export default function DeleteImageDialog({ repository, reference, notify, onClose, onDeleted }) {
  const query = useApiQuery(
    `/api/v1/Registry/manifest/tags?repositoryName=${encodeURIComponent(repository)}&reference=${encodeURIComponent(reference)}`
  )
  const [deleting, setDeleting] = useState(false)

  const isDigest = reference.includes(':')
  const image = `${repository}${isDigest ? '@' : ':'}${reference}`
  const found = query.data
  const otherTags = (found?.tags || []).filter((t) => t !== reference)
  const tagCount = otherTags.length + (isDigest ? 0 : 1)
  const shown = otherTags.slice(0, SHOWN_TAGS)
  const hidden = otherTags.length - shown.length

  async function handleDelete() {
    setDeleting(true)
    try {
      await api.del(
        `/api/v1/Registry/manifest?repositoryName=${encodeURIComponent(repository)}&reference=${encodeURIComponent(reference)}`
      )
      const names = otherTags.length > SHOWN_TAGS ? [...shown, `${hidden} more`] : otherTags
      notify(`Deleted ${joinNames([image, ...names])}`, 'ok')
      onDeleted()
    } catch (err) {
      notify(err.message, 'err')
      setDeleting(false)
    }
  }

  let text
  if (query.loading) {
    text = (
      <>
        <span className="spin" /> Checking which tags point to this image…
      </>
    )
  } else if (!found) {
    text = 'MobyGuard could not check which tags point to this image. Deleting it removes every tag that does.'
  } else if (otherTags.length === 0) {
    text = isDigest ? 'No tag points to this image. It is deleted from the registry.' : 'The image is deleted from the registry.'
  } else {
    text = isDigest ? (
      'These tags point to this image. Deleting it removes them too:'
    ) : (
      <>
        <code>{reference}</code> is not the only tag of this image. Deleting it also removes:
      </>
    )
  }

  return (
    <Modal title={`Delete ${image}?`} onClose={onClose}>
      <p className="modal-text" aria-live="polite">{text}</p>
      {shown.length > 0 && (
        <div className="chip-list">
          {shown.map((tag) => (
            <code key={tag}>{tag}</code>
          ))}
          {hidden > 0 && <span className="muted">and {hidden} more</span>}
        </div>
      )}
      {found && !found.allTagsChecked && (
        <p className="modal-text warn-text">Some tags could not be read, so others may be removed as well.</p>
      )}
      <div className="modal-foot">
        <button type="button" className="ghost" data-autofocus onClick={onClose} disabled={deleting}>
          Cancel
        </button>
        <button type="button" className="danger solid" onClick={handleDelete} disabled={query.loading || deleting}>
          {deleting ? <span className="spin" /> : null}
          {otherTags.length > 0 ? `Delete image and ${tagCount} ${tagCount === 1 ? 'tag' : 'tags'}` : 'Delete image'}
        </button>
      </div>
    </Modal>
  )
}
