/**
 * An HTTPS certificate fingerprint (SHA-256, AB:CD:…), split in four lines of eight pairs so two can be compared
 * by eye, line by line. Browsers show the same value in their certificate details.
 */
export function Fingerprint({ value }: { value: string }) {
  const pairs = value.split(":");
  const lines = [0, 8, 16, 24].map((start) => pairs.slice(start, start + 8).join(" "));
  return (
    <code className="block rounded-md bg-muted px-3 py-2 font-mono text-sm leading-relaxed tracking-wide select-all">
      {lines.map((line) => (
        <span key={line} className="block whitespace-nowrap">
          {line}
        </span>
      ))}
    </code>
  );
}
