import { useState, type SubmitEvent } from 'react';
import { AdminDisabledError, AdminKeyRejectedError, fetchAdminInfo } from '../api/admin';
import { Logo } from './Logo';

interface KeyScreenProps {
  notice: string | null;
  onAccepted: (adminKey: string) => void;
}

// The key is checked against /admin/info before it is kept, so a typo never reaches sessionStorage.
export function KeyScreen({ notice, onAccepted }: KeyScreenProps) {
  const [value, setValue] = useState('');
  const [checking, setChecking] = useState(false);
  const [error, setError] = useState<string | null>(null);

  async function submit(event: SubmitEvent<HTMLFormElement>) {
    event.preventDefault();
    // A pasted key often carries a trailing newline; the gateway's key never has surrounding whitespace.
    const key = value.trim();
    if (key.length === 0) {
      setError('Paste the admin key.');
      return;
    }

    setChecking(true);
    setError(null);
    try {
      await fetchAdminInfo(key);
      onAccepted(key);
    } catch (failure) {
      setChecking(false);
      if (failure instanceof AdminKeyRejectedError) {
        setError('The gateway rejected this key.');
      } else if (failure instanceof AdminDisabledError) {
        setError('This gateway has no admin endpoints: Weir:Admin:ApiKey is not set.');
      } else if (failure instanceof Error) {
        setError(failure.message);
      } else {
        setError('Checking the key failed.');
      }
    }
  }

  return (
    <main className="key-screen">
      <form
        className="key-card"
        onSubmit={(event) => {
          void submit(event);
        }}
        aria-labelledby="key-title"
      >
        <span className="key-mark">
          <Logo size={32} />
        </span>
        <h1 id="key-title" className="key-title">
          Weir Console
        </h1>
        <p className="muted">
          Paste the gateway&apos;s admin key. It stays in this tab only and is forgotten when the tab closes.
        </p>
        {notice !== null && (
          <p className="callout callout-warning" role="status">
            {notice}
          </p>
        )}
        <label className="field-label" htmlFor="admin-key">
          Admin key
        </label>
        <input
          id="admin-key"
          className="input mono"
          type="password"
          placeholder="Paste the admin key"
          autoComplete="off"
          spellCheck={false}
          value={value}
          onChange={(event) => {
            setValue(event.target.value);
          }}
          aria-invalid={error !== null}
          aria-describedby={error !== null ? 'admin-key-error' : undefined}
        />
        {error !== null && (
          <p id="admin-key-error" className="field-error" role="alert">
            {error}
          </p>
        )}
        <button className="button button-primary" type="submit" disabled={checking}>
          {checking ? 'Checking…' : 'Open Console'}
        </button>
        {/* Where the local AppHost keeps the key: a development hint, left out of a production build. */}
        {import.meta.env.DEV && (
          <p className="hint">
            Local AppHost: the key is in its secrets as <code className="mono">Parameters:admin-api-key</code>.
          </p>
        )}
      </form>
    </main>
  );
}
