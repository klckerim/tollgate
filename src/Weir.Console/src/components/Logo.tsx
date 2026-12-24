// The Weir mark: the upstream water surface (the wave) spilling over a low dam's crest and falling past its downstream
// face. One color: currentColor. public/favicon.svg is the same drawing in the accent color.
export function Logo({ size = 24 }: { size?: number }) {
  return (
    <svg
      width={size}
      height={size}
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth="2"
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
      focusable="false"
    >
      <path d="M3 21v-9h9.5l3.5 9Z" fill="currentColor" stroke="none" />
      <path d="M2 7.5c2-1.8 4-1.8 6 0s4 1.8 6 0c3.6 0 5.6 4 6.4 8.5L21 21" />
    </svg>
  );
}
