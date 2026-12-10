/**
 * A device: its names (from local DNS records or the router) with the address underneath in small grey text,
 * or just the address when it has no name.
 */
export function ClientLabel({ address, names }: { address: string; names?: string[] | null }) {
  if (!names || names.length === 0) return <span title={address}>{address}</span>;
  const joined = names.join(", ");
  return (
    <span className="block min-w-0" title={`${joined} (${address})`}>
      <span className="block truncate">{joined}</span>
      <span className="block truncate text-xs text-muted-foreground">{address}</span>
    </span>
  );
}
