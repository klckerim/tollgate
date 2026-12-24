import { createContext, useCallback, useContext, useMemo, type ReactNode } from 'react';
import { AdminKeyRejectedError } from './admin';

// Every /admin call goes through `call`, so a 401 from any endpoint lands in one place: the key is forgotten and the
// key screen comes back (SPEC §14.3, C11).
type AdminCall = <T>(request: (adminKey: string) => Promise<T>) => Promise<T>;

const AdminSessionContext = createContext<AdminCall | null>(null);

interface AdminSessionProps {
  adminKey: string;
  onKeyRejected: () => void;
  children: ReactNode;
}

export function AdminSession({ adminKey, onKeyRejected, children }: AdminSessionProps) {
  const call = useCallback<AdminCall>(
    async (request) => {
      try {
        return await request(adminKey);
      } catch (error) {
        if (error instanceof AdminKeyRejectedError) {
          onKeyRejected();
        }
        throw error;
      }
    },
    [adminKey, onKeyRejected],
  );
  const value = useMemo(() => call, [call]);
  return <AdminSessionContext value={value}>{children}</AdminSessionContext>;
}

export function useAdminCall(): AdminCall {
  const call = useContext(AdminSessionContext);
  if (call === null) {
    throw new Error('useAdminCall needs an <AdminSession>.');
  }
  return call;
}
