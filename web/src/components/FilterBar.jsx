import Icon from './Icon'

/**
 * The filter bar of the list pages: pick a field, then type a value or choose one.
 *
 * `fields` lists the fields that can be filtered: `{ value, label, placeholder }`, or with `options` and
 * `optionsPlaceholder` for a field whose value is chosen from a list. `onChange(field, value)` reports edits;
 * switching the field clears the value. With `onSearch` the filter applies when submitted (server-side lists);
 * without it, the page applies it as the user types.
 */
export default function FilterBar({ fields, field, value, onChange, onSearch, onClear }) {
  const selected = fields.find((f) => f.value === field)

  return (
    <div className="card filter-bar">
      <form
        className="row"
        onSubmit={(e) => {
          e.preventDefault()
          onSearch?.()
        }}
      >
        <select
          className="filter-field"
          aria-label="Filter by"
          value={field}
          onChange={(e) => onChange(e.target.value, '')}
        >
          <option value="0">All Fields (No Filter)</option>
          {fields.map((f) => (
            <option key={f.value} value={f.value}>{f.label}</option>
          ))}
        </select>

        {selected?.options ? (
          <select
            className="filter-value"
            aria-label="Filter value"
            value={value}
            onChange={(e) => onChange(field, e.target.value)}
          >
            <option value="">{selected.optionsPlaceholder}</option>
            {selected.options.map((o) => (
              <option key={o.value} value={o.value}>{o.label}</option>
            ))}
          </select>
        ) : (
          <input
            type="text"
            className="filter-value"
            aria-label="Filter value"
            disabled={!selected}
            placeholder={selected ? selected.placeholder || 'Enter search value…' : 'Select a filter field first…'}
            value={value}
            onChange={(e) => onChange(field, e.target.value)}
          />
        )}

        {onSearch && (
          <button type="submit">
            <Icon name="search" size={14} /> Search
          </button>
        )}

        {selected && (
          <button type="button" className="ghost" onClick={onClear}>
            Clear
          </button>
        )}
      </form>
    </div>
  )
}
