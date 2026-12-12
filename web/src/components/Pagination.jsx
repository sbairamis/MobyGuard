/** Previous / Next paging under a table, with "Page 2 of 5 (87 accounts)". Hidden when everything fits on one page. */
export default function Pagination({ page, pageSize, total, noun, onPageChange }) {
  const totalPages = Math.max(1, Math.ceil(total / pageSize))
  if (totalPages <= 1) return null

  return (
    <div className="pagination-bar">
      <span className="muted pagination-summary">
        Page {page} of {totalPages} ({total} {noun})
      </span>
      <div className="row pagination-buttons">
        <button className="sm" disabled={page <= 1} onClick={() => onPageChange(page - 1)}>
          Previous
        </button>
        <button className="sm" disabled={page >= totalPages} onClick={() => onPageChange(page + 1)}>
          Next
        </button>
      </div>
    </div>
  )
}
