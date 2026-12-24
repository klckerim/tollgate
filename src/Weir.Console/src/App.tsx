import { useCallback, useState } from 'react';
import { clearAdminKey, readAdminKey, saveAdminKey } from './api/adminKeyStore';
import { ConsoleShell } from './components/ConsoleShell';
import { KeyScreen } from './components/KeyScreen';

export function App() {
  const [adminKey, setAdminKey] = useState<string | null>(readAdminKey);
  const [notice, setNotice] = useState<string | null>(null);

  const accept = useCallback((key: string) => {
    saveAdminKey(key);
    setNotice(null);
    setAdminKey(key);
  }, []);

  // Any 401 from /admin: forget the key and ask again (SPEC §14.3).
  const keyRejected = useCallback(() => {
    clearAdminKey();
    setNotice('The gateway no longer accepts the saved admin key. Paste the current one.');
    setAdminKey(null);
  }, []);

  const signOut = useCallback(() => {
    clearAdminKey();
    setNotice(null);
    setAdminKey(null);
  }, []);

  if (adminKey === null) {
    return <KeyScreen notice={notice} onAccepted={accept} />;
  }
  return <ConsoleShell adminKey={adminKey} onKeyRejected={keyRejected} onSignOut={signOut} />;
}
