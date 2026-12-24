// The operator pastes the admin key once; it lives in sessionStorage, so it is gone when the tab closes (SPEC §14.3).
const storageKey = 'weir.adminKey';

export function readAdminKey(): string | null {
  return sessionStorage.getItem(storageKey);
}

export function saveAdminKey(key: string): void {
  sessionStorage.setItem(storageKey, key);
}

export function clearAdminKey(): void {
  sessionStorage.removeItem(storageKey);
}
