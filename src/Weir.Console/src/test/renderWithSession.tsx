import { render } from '@testing-library/react';
import type { ReactElement } from 'react';
import { AdminSession } from '../api/AdminSession';

export const testAdminKey = 'admin-key-0123456789abcdefghijklmnop';

export function renderWithSession(ui: ReactElement, onKeyRejected: () => void = () => undefined) {
  return render(
    <AdminSession adminKey={testAdminKey} onKeyRejected={onKeyRejected}>
      {ui}
    </AdminSession>,
  );
}
