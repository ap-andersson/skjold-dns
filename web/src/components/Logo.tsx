/**
 * The SkjoldDNS logo: a shield split into blue (let through) and red (stopped).
 * The drawing is public/logo.svg; it takes its colours from --logo-* in index.css, so it follows the theme.
 * The browser tab uses a simpler version (public/favicon.svg) that stays readable at 16 px.
 */
export function Logo({ className }: { className?: string }) {
  return (
    <svg viewBox="468 178 1113 1274" aria-hidden="true" className={className}>
      <use href="/logo.svg#mark" />
    </svg>
  );
}
