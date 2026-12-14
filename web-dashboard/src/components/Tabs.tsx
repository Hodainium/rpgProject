export function Tabs<T extends string>({ label, tabs, value, onChange, names }: {
  label: string;
  tabs: readonly T[];
  value: T;
  onChange: (tab: T) => void;
  names: Record<T, string>;
}) {
  return (
    <div role="tablist" aria-label={label} className="tabs">
      {tabs.map((tab) => (
        <button key={tab} type="button" role="tab" aria-selected={tab === value} className="tab" onClick={() => onChange(tab)}>
          {names[tab]}
        </button>
      ))}
    </div>
  );
}
