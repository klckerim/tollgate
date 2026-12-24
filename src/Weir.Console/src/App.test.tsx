import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { App } from './App';
import { FakeGateway, invalidKey, json } from './test/fakeFetch';

const adminKey = 'admin-key-0123456789abcdefghijklmnop';
const storageKey = 'weir.adminKey';
const info = { dashboardUrl: 'https://localhost:17000', chaosEnabled: true };

// A gateway that accepts the key: info, an empty request log and no tenants.
function acceptingGateway() {
  return new FakeGateway()
    .on('GET /admin/info', () => json(200, info))
    .on('GET /admin/requests', () => json(200, { items: [], nextBefore: null }))
    .on('GET /admin/tenants', () => json(200, { items: [] }));
}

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

  it('An_accepted_key_is_sent_as_a_bearer_token_kept_in_session_storage_and_opens_the_requests_screen', async () => {
    const gateway = acceptingGateway().install();
    render(<App />);

    await enterKey(`  ${adminKey}\n`);

    expect(await screen.findByRole('heading', { name: 'Requests' })).toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'Requests' })).toHaveAttribute('aria-current', 'page');
    expect(await screen.findByText('No requests yet.')).toBeInTheDocument();
    expect(sessionStorage.getItem(storageKey)).toBe(adminKey);
    expect(localStorage.length).toBe(0);
    expect(gateway.calls.length).toBeGreaterThan(2);
    for (const call of gateway.calls) {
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
    acceptingGateway().install();

    render(<App />);

    expect(await screen.findByRole('heading', { name: 'Requests' })).toBeInTheDocument();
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

  it('A_401_from_the_requests_endpoint_also_returns_to_the_key_screen', async () => {
    sessionStorage.setItem(storageKey, adminKey);
    new FakeGateway()
      .on('GET /admin/info', () => json(200, info))
      .on('GET /admin/tenants', () => json(200, { items: [] }))
      .on('GET /admin/requests', invalidKey)
      .install();

    render(<App />);

    expect(await screen.findByLabelText('Admin key')).toBeInTheDocument();
    expect(screen.getByRole('status')).toHaveTextContent('no longer accepts the saved admin key');
    expect(sessionStorage.getItem(storageKey)).toBeNull();
  });

  it('A_401_from_the_tenants_endpoint_also_returns_to_the_key_screen', async () => {
    sessionStorage.setItem(storageKey, adminKey);
    new FakeGateway()
      .on('GET /admin/info', () => json(200, info))
      .on('GET /admin/requests', () => json(200, { items: [], nextBefore: null }))
      .on('GET /admin/tenants', invalidKey)
      .install();

    render(<App />);

    expect(await screen.findByLabelText('Admin key')).toBeInTheDocument();
    expect(sessionStorage.getItem(storageKey)).toBeNull();
  });

  it('The_key_screen_shows_where_the_local_key_lives_only_in_a_development_build', () => {
    new FakeGateway().install();
    const { unmount } = render(<App />);
    expect(screen.getByText(/Parameters:admin-api-key/)).toBeInTheDocument();
    expect(screen.getByLabelText('Admin key')).toHaveAttribute('placeholder', 'Paste the admin key');
    unmount();

    vi.stubEnv('DEV', false);
    render(<App />);
    expect(screen.queryByText(/Parameters:admin-api-key/)).not.toBeInTheDocument();
  });

  it('Sign_out_forgets_the_key', async () => {
    sessionStorage.setItem(storageKey, adminKey);
    acceptingGateway().install();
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
