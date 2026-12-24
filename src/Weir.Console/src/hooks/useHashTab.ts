import { useSyncExternalStore } from 'react';

// Hash-based tabs (SPEC §14.2: no router). An unknown or empty hash shows the first tab.
export const tabs = ['requests', 'tenants', 'playground', 'chaos'] as const;
export type Tab = (typeof tabs)[number];

function subscribe(onChange: () => void): () => void {
  window.addEventListener('hashchange', onChange);
  return () => {
    window.removeEventListener('hashchange', onChange);
  };
}

function currentTab(): Tab {
  const hash = window.location.hash.replace(/^#/, '');
  return tabs.find((tab) => tab === hash) ?? 'requests';
}

export function useHashTab(): Tab {
  return useSyncExternalStore(subscribe, currentTab);
}
