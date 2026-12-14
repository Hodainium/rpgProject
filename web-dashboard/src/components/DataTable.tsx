import type { ReactNode } from 'react';
import { n } from '../lib/format';

export interface Column<R> {
  header: string;
  /** The cell; a number is formatted and right-aligned. */
  cell: (row: R) => ReactNode | number;
  /** The column's bar: each value against the column's largest. */
  bar?: (row: R) => number;
  numeric?: boolean;
  rowHeader?: boolean;
}

export function DataTable<R>({ columns, rows, rowKey, empty = 'Nothing in this window yet.' }: {
  columns: Column<R>[];
  rows: readonly R[];
  rowKey: (row: R, index: number) => string;
  empty?: string;
}) {
  const maxima = columns.map((c) => (c.bar ? Math.max(1, ...rows.map(c.bar)) : 1));
  return (
    <div className="table-box">
      <table className="t">
        <thead>
          <tr>
            {columns.map((c) => (
              <th key={c.header} scope="col" className={c.numeric ? 'num' : undefined}>{c.header}</th>
            ))}
          </tr>
        </thead>
        <tbody>
          {rows.length === 0 ? (
            <tr><td colSpan={columns.length} className="muted">{empty}</td></tr>
          ) : (
            rows.map((row, index) => (
              <tr key={rowKey(row, index)}>
                {columns.map((c, i) => {
                  const value = c.cell(row);
                  const content = typeof value === 'number' ? n(value) : value;
                  const body = c.bar ? (
                    <div className="bar-cell">
                      <span className="bar-value">{content}</span>
                      <span className="bar-track"><span className="bar-fill" style={{ width: `${(c.bar(row) / (maxima[i] ?? 1)) * 100}%` }} /></span>
                    </div>
                  ) : content;
                  return c.rowHeader ? (
                    <th key={c.header} scope="row">{body}</th>
                  ) : (
                    <td key={c.header} className={c.numeric ? 'num' : undefined}>{body}</td>
                  );
                })}
              </tr>
            ))
          )}
        </tbody>
      </table>
    </div>
  );
}
