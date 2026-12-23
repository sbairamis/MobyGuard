/**
 * "Showing 16–24 of 24 accounts" under a table, with Previous / Next when the list has more than one page. `noun` is
 * `[singular, plural]`, e.g. `['account', 'accounts']`.
 */
export default function Pagination({ page, pageSize, total, noun, onPageChange }) {
  const [one, many] = noun
  if (total <= 0) return null
  const totalPages = Math.max(1, Math.ceil(total / pageSize))
  const first = (page - 1) * pageSize + 1
  const last = Math.min(total, page * pageSize)

  return (
    <div className="pagination-bar">
      <span className="muted pagination-summary">
        {totalPages > 1 ? `Showing ${first}–${last} of ${total} ${many}` : `${total} ${total === 1 ? one : many}`}
      </span>
      {totalPages > 1 && (
        <nav className="row pagination-buttons" aria-label="Pages">
          <button className="sm" disabled={page <= 1} onClick={() => onPageChange(page - 1)}>
            Previous
          </button>
          <button className="sm" disabled={page >= totalPages} onClick={() => onPageChange(page + 1)}>
            Next
          </button>
        </nav>
      )}
    </div>
  )
}
