/** The SkjoldDNS mark: a shield split into fjord blue (let through) and lingonberry (stopped). */
export function Shield({ className }: { className?: string }) {
  return (
    <svg viewBox="0 0 32 32" aria-hidden="true" className={className}>
      <path d="M16 2 4 6.5v8.2c0 7.3 5 12.9 12 15.3 7-2.4 12-8 12-15.3V6.5Z" fill="var(--allowed)" />
      <path d="M16 5.2v21.6c5.4-2.2 9-6.7 9-12.1V8.6Z" fill="var(--blocked)" />
    </svg>
  );
}
