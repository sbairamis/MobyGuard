/**
 * What an empty list shows: what is missing, why it matters (`children`), and the step to take next (`action`, a
 * button). A list that is empty because of a search says so and offers to clear it instead.
 */
export default function EmptyState({ title, children, action }) {
  return (
    <div className="empty-state">
      <b>{title}</b>
      {children && <p>{children}</p>}
      {action}
    </div>
  )
}
