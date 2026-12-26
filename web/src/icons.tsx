import type { ReactNode } from "react";

/** The logo: a coin that is a C, with a T lying in it. Same drawing as public/favicon.svg; the pictures are made from it by scripts/logo.py. */
export function Logo({ size = 30 }: { size?: number }) {
  return (
    <svg aria-hidden="true" width={size} height={size} viewBox="0 0 32 32">
      <rect width="32" height="32" rx="7" fill="#007a47" />
      <path d="M22.6 11.2a9 9 0 1 0 0 9.6M6 16h7.8" stroke="#fff" strokeWidth="3.6" fill="none" strokeLinecap="round" />
      <circle cx="23.4" cy="16" r="2.2" fill="#fff" />
    </svg>
  );
}

// One family: 24 px grid, 1.75 px lines, no fills.
const paths = {
  overview: <><rect x="3" y="3" width="8" height="10" rx="1.5" /><rect x="13" y="3" width="8" height="6" rx="1.5" /><rect x="3" y="16" width="8" height="5" rx="1.5" /><rect x="13" y="12" width="8" height="9" rx="1.5" /></>,
  money: <><path d="M4 4h16v16H4z" /><path d="M4 9h16M9 9v11M13 13h4M13 16.5h4" /></>,
  receipts: <><path d="M6 3h12v18l-3-2-3 2-3-2-3 2z" /><path d="M9.5 8h5M9.5 12h5" /></>,
  inventory: <><path d="M4 8l8-4 8 4v8.5l-8 4-8-4z" /><path d="M4 8l8 4 8-4M12 12v8.5M8 6l8 4" /></>,
  communities: <><circle cx="9" cy="8" r="3.2" /><path d="M3 20c0-3.6 2.7-6 6-6s6 2.4 6 6" /><path d="M16 5.2a3 3 0 0 1 0 5.6M18 14.6c1.9.9 3 2.9 3 5.4" /></>,
  settings: <><path d="M4 7h9M19 7h1M4 17h1M11 17h9" /><circle cx="16" cy="7" r="2.5" /><circle cx="8" cy="17" r="2.5" /></>,
  projects: <><path d="M4 5h16v14H4z" /><path d="M8 15l3-4 2.5 2.5L17 9" /></>,
  documents: <><path d="M6 3h8l4 4v14H6z" /><path d="M14 3v4h4M9 12h6M9 16h6" /></>,
  page: <><path d="M5 3h14v18H5z" /><path d="M8 8h8M8 12h8M8 16h5" /></>,
  list: <><path d="M10 6h10M10 12h10M10 18h10" /><path d="M3.5 6l1.3 1.3L7 5M3.5 12l1.3 1.3L7 11M3.5 18l1.3 1.3L7 17" /></>,
  help: <><circle cx="12" cy="12" r="8.5" /><path d="M9.6 9.6a2.5 2.5 0 1 1 3.6 2.3c-.8.4-1.2.9-1.2 1.8M12 16.8v.1" /></>,
  clock: <><circle cx="12" cy="12" r="8.5" /><path d="M12 7.5V12l3 2" /></>,
  calendar: <><path d="M4 6h16v14H4zM4 10.5h16M8 3.5V7M16 3.5V7" /></>,
  trend: <path d="M4 19V5M4 19h16M7.5 15l4-4 3 2.5L20 8" />,
  wallet: <><path d="M4 7h14v12H4zM4 7l11-3v3M18 11h3v4h-3" /></>,
  food: <path d="M7 3v8M5 3v5a2 2 0 004 0V3M7 11v10M17 3c-2 1-3 3.5-3 6.5V13h3zM17 13v8" />,
  user: <><circle cx="12" cy="8" r="3.5" /><path d="M5 20c0-3.8 3.1-6.5 7-6.5s7 2.7 7 6.5" /></>,
  out: <path d="M10 4H5v16h5M15 8l4 4-4 4M19 12H10" />,
  left: <path d="M15 5l-7 7 7 7" />,
  down: <path d="M6 9l6 6 6-6" />,
  right: <path d="M9 5l7 7-7 7" />,
  camera: <><path d="M4 8h3l1.5-2.5h7L17 8h3v11H4z" /><circle cx="12" cy="13" r="3.4" /></>,
  plus: <path d="M12 5v14M5 12h14" />,
  light: <path d="M13 3L6 13.5h5L10 21l8-11h-5.5z" />,
  grip: <path d="M5 9h14M5 15h14" />,
  edit: <><path d="M4 20l1-4.5L16.5 4 20 7.5 8.5 19z" /><path d="M14 6.5l3.5 3.5" /></>,
  check: <path d="M5 12.5l4.5 4.5L19 7.5" />,
  close: <path d="M6 6l12 12M18 6L6 18" />,
} satisfies Record<string, ReactNode>;

export type IconName = keyof typeof paths;

export function Icon({ name, size = 20 }: { name: IconName; size?: number }) {
  return (
    <svg aria-hidden="true" width={size} height={size} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.75" strokeLinecap="round" strokeLinejoin="round">
      {paths[name]}
    </svg>
  );
}
