import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import { App } from './App';
import { FakeGateway, invalidKey, json } from './test/fakeFetch';

const adminKey = 'admin-key-0123456789abcdefghijklmnop';
const storageKey = 'weir.adminKey';
const info = { dashboardUrl: 'https://localhost:17000', chaosEnabled: true };

async function enterKey(key: string) {
  const user = userEvent.setup();
  await user.type(screen.getByLabelText('Admin key'), key);
  await user.click(screen.getByRole('button', { name: 'Open Console' }));
}

describe('admin key screen (C11)', () => {
  it('Without_an_admin_key_the_key_screen_is_shown', () => {
    const gateway = new FakeGateway().install();

    render(<App />);

    expect(screen.getByLabelText('Admin key')).toHaveAttribute('type', 'password');
    expect(screen.queryByRole('button', { name: 'Sign out' })).not.toBeInTheDocument();
    expect(gateway.calls).toHaveLength(0);
  });

  it('An_accepted_key_is_sent_as_a_bearer_token_kept_in_session_storage_and_opens_the_console', async () => {
    const gateway = new FakeGateway().on('GET /admin/info', () => json(200, info)).install();
    render(<App />);

    await enterKey(`  ${adminKey}\n`);

    expect(await screen.findByRole('heading', { name: 'Connected' })).toBeInTheDocument();
    expect(sessionStorage.getItem(storageKey)).toBe(adminKey);
    expect(localStorage.length).toBe(0);
    const sent = gateway.callsTo('/admin/info');
    expect(sent.length).toBeGreaterThan(0);
    for (const call of sent) {
      expect(call.headers.get('Authorization')).toBe(`Bearer ${adminKey}`);
    }
  });

  it('A_rejected_key_is_not_stored_and_the_key_screen_says_so', async () => {
    new FakeGateway().on('GET /admin/info', invalidKey).install();
    render(<App />);

    await enterKey('wrong-key-0123456789abcdefghijklmnopq');

    expect(await screen.findByRole('alert')).toHaveTextContent('The gateway rejected this key.');
    expect(sessionStorage.getItem(storageKey)).toBeNull();
    expect(screen.queryByRole('button', { name: 'Sign out' })).not.toBeInTheDocument();
  });

  it('A_401_from_admin_clears_the_saved_key_and_shows_the_key_screen_again', async () => {
    sessionStorage.setItem(storageKey, adminKey);
    new FakeGateway().on('GET /admin/info', invalidKey).install();

    render(<App />);

    expect(await screen.findByLabelText('Admin key')).toBeInTheDocument();
    expect(screen.getByRole('status')).toHaveTextContent('no longer accepts the saved admin key');
    expect(sessionStorage.getItem(storageKey)).toBeNull();
  });

  it('A_saved_key_opens_the_console_without_asking_again', async () => {
    sessionStorage.setItem(storageKey, adminKey);
    new FakeGateway().on('GET /admin/info', () => json(200, info)).install();

    render(<App />);

    expect(await screen.findByRole('heading', { name: 'Connected' })).toBeInTheDocument();
    expect(screen.queryByLabelText('Admin key')).not.toBeInTheDocument();
  });

  it('A_server_error_keeps_the_saved_key_and_shows_the_error', async () => {
    sessionStorage.setItem(storageKey, adminKey);
    new FakeGateway()
      .on('GET /admin/info', () =>
        json(500, { error: { message: 'Internal error.', type: 'server_error', param: null, code: 'internal_error' } }),
      )
      .install();

    render(<App />);

    expect(await screen.findByRole('alert')).toHaveTextContent('500: Internal error.');
    expect(sessionStorage.getItem(storageKey)).toBe(adminKey);
  });

  it('Sign_out_forgets_the_key', async () => {
    sessionStorage.setItem(storageKey, adminKey);
    new FakeGateway().on('GET /admin/info', () => json(200, info)).install();
    render(<App />);

    await userEvent.setup().click(await screen.findByRole('button', { name: 'Sign out' }));

    expect(screen.getByLabelText('Admin key')).toBeInTheDocument();
    expect(sessionStorage.getItem(storageKey)).toBeNull();
  });

  it('A_gateway_without_admin_endpoints_is_reported_on_the_key_screen', async () => {
    new FakeGateway().on('GET /admin/info', () => new Response(null, { status: 404 })).install();
    render(<App />);

    await enterKey(adminKey);

    expect(await screen.findByRole('alert')).toHaveTextContent('Weir:Admin:ApiKey is not set');
    expect(sessionStorage.getItem(storageKey)).toBeNull();
  });

  it('An_empty_key_is_not_sent', async () => {
    const gateway = new FakeGateway().install();
    render(<App />);

    await userEvent.setup().click(screen.getByRole('button', { name: 'Open Console' }));

    expect(screen.getByRole('alert')).toHaveTextContent('Paste the admin key.');
    expect(gateway.calls).toHaveLength(0);
  });
});
