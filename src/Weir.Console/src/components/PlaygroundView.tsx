import { useEffect, useRef, useState, type KeyboardEvent, type ReactNode } from 'react';
import {
  AdminKeyRejectedError,
  fetchRequests,
  fetchTenants,
  isAbort,
  type RequestRow,
  type TenantRow,
} from '../api/admin';
import { useAdminCall } from '../api/AdminSession';
import {
  fetchModels,
  GatewayUnreachableError,
  isTenantKey,
  playgroundMaxCompletionTokens,
  sendChat,
  tenantKeyPrefix,
  type ChatOutcome,
  type WeirHeaders,
} from '../api/gateway';
import { billedTokens, costCell, formatInteger, formatLatency, traceUrl } from '../format';
import { explainError, type ErrorExplanation } from '../playgroundErrors';
import { CopyButton, ExternalIcon } from './CopyButton';

interface PlaygroundViewProps {
  dashboardUrl: string | null;
  chaosEnabled: boolean;
}

export const examplePrompts = [
  'Explain in two sentences what an LLM gateway does.',
  'Write a haiku about rate limits.',
  'Give three tips for keeping LLM API costs down.',
] as const;

/** What the gateway said about a well-formed key. */
type CheckState =
  { kind: 'ready'; aliases: string[] } | { kind: 'rejected'; explanation: ErrorExplanation } | { kind: 'unreachable' };

type KeyState = { kind: 'empty' } | { kind: 'malformed' } | { kind: 'checking' } | CheckState;

type LogState =
  | { kind: 'loading' }
  | { kind: 'found'; row: RequestRow }
  | { kind: 'none'; reason: string }
  | { kind: 'failed'; message: string };

/** The tenant list read again right after the request, so budget figures match what the request left behind. */
type TenantsAfter = { kind: 'loading' } | { kind: 'loaded'; items: TenantRow[] } | { kind: 'failed' };

type RunState =
  | { kind: 'idle' }
  | { kind: 'sending' }
  | {
      kind: 'done';
      outcome: ChatOutcome;
      alias: string;
      /** The display prefix of the key the request was sent with (the field may have changed since). */
      keyPrefix: string;
      browserMs: number;
      log: LogState;
      tenantsAfter: TenantsAfter;
    }
  | { kind: 'unreachable' };

// Refusals Weir answers before metering: counted in metrics, never written to request_log (SPEC §5.6).
const unloggedCodes = new Set(['invalid_api_key', 'rate_limited', 'server_overloaded']);

/**
 * Playground (SPEC §14.6 screen 3): send one chat completion with a tenant key and show what the gateway did with it,
 * from the `x-weir-*` headers and the request's log row. The tenant key, the prompt and the completion live only in
 * this component's state: never in storage, the URL or a log (§14.6 privacy).
 */
export function PlaygroundView({ dashboardUrl, chaosEnabled }: PlaygroundViewProps) {
  const call = useAdminCall();
  const [tenantKey, setTenantKey] = useState('');
  const [check, setCheck] = useState<{ key: string; state: CheckState } | null>(null);
  const [tenants, setTenants] = useState<TenantRow[]>([]);
  const [alias, setAlias] = useState('');
  const [prompt, setPrompt] = useState('');
  const [run, setRun] = useState<RunState>({ kind: 'idle' });
  const sendController = useRef<AbortController | null>(null);

  const trimmedKey = tenantKey.trim();
  const validKey = isTenantKey(trimmedKey) ? trimmedKey : null;
  const keyState: KeyState =
    validKey === null
      ? { kind: trimmedKey.length === 0 ? 'empty' : 'malformed' }
      : check?.key === validKey
        ? check.state
        : { kind: 'checking' };
  // The tenant behind the key, matched by its display prefix (the key itself never goes to /admin). Two tenants can
  // share a prefix in theory; then the log lookup tries each.
  const candidates = validKey === null ? [] : tenants.filter((t) => t.keyPrefix === tenantKeyPrefix(validKey));

  // A well-formed key loads the tenant's aliases (with that key, so it counts against its RPM like any client) and the
  // tenant list (with the admin key) to find which tenant it is.
  useEffect(() => {
    if (validKey === null) {
      return;
    }
    const controller = new AbortController();
    fetchModels(validKey, controller.signal).then(
      (outcome) => {
        if (outcome.kind === 'models') {
          setCheck({ key: validKey, state: { kind: 'ready', aliases: outcome.aliases } });
          setAlias((current) => (outcome.aliases.includes(current) ? current : (outcome.aliases[0] ?? '')));
        } else {
          setCheck({
            key: validKey,
            state: {
              kind: 'rejected',
              explanation: explainError({
                status: outcome.status,
                error: outcome.error,
                retryAfterSeconds: outcome.headers.retryAfterSeconds,
                alias: '',
                allowedAliases: [],
              }),
            },
          });
        }
      },
      (failure: unknown) => {
        if (!isAbort(failure)) {
          setCheck({ key: validKey, state: { kind: 'unreachable' } });
        }
      },
    );
    call((adminKey) => fetchTenants(adminKey, controller.signal)).then(setTenants, () => {
      // Only the tenant's name and the log lookup depend on it; the Playground works without.
    });
    return () => {
      controller.abort();
    };
  }, [validKey, call]);

  useEffect(
    () => () => {
      sendController.current?.abort();
    },
    [],
  );

  async function findLogRow(requestId: string, tenantIds: string[], signal: AbortSignal): Promise<RequestRow | null> {
    for (const tenantId of tenantIds) {
      const page = await call((adminKey) => fetchRequests(adminKey, { tenantId, traceId: requestId }, signal));
      const row = page.items[0];
      if (row !== undefined) {
        return row;
      }
    }
    return null;
  }

  async function submit() {
    if (
      validKey === null ||
      keyState.kind !== 'ready' ||
      alias === '' ||
      prompt.trim() === '' ||
      run.kind === 'sending'
    ) {
      return;
    }
    sendController.current?.abort();
    const controller = new AbortController();
    sendController.current = controller;
    const sentAlias = alias;
    const keyPrefix = tenantKeyPrefix(validKey);
    const cachedIds = candidates.map((t) => t.id);
    setRun({ kind: 'sending' });

    const started = performance.now();
    let outcome: ChatOutcome;
    try {
      outcome = await sendChat(validKey, sentAlias, prompt, controller.signal);
    } catch (failure) {
      if (!isAbort(failure)) {
        setRun(failure instanceof GatewayUnreachableError ? { kind: 'unreachable' } : { kind: 'idle' });
      }
      return;
    }
    const browserMs = Math.round(performance.now() - started);
    const requestId = outcome.headers.requestId;
    const code = outcome.kind === 'error' ? outcome.error.code : null;
    const done = { kind: 'done', outcome, alias: sentAlias, keyPrefix } as const;
    const update = (change: (current: Extract<RunState, { kind: 'done' }>) => RunState) => {
      setRun((current) => (current.kind === 'done' && current.outcome === outcome ? change(current) : current));
    };

    // Every request can change the tenant's budget (a charge, a release, other requests settling meanwhile): read the
    // tenants again, for the summary next to the key and for the budget figures of an error, which carries no
    // x-weir-budget-remaining (SPEC §5.1).
    // Kept here too: the read can answer before the run is 'done' (the log lookup below may wait for it), and then
    // update() has nothing to change yet.
    let after: TenantsAfter = { kind: 'loading' };
    const tenantsAfter = call((adminKey) => fetchTenants(adminKey, controller.signal)).then(
      (items) => {
        setTenants(items);
        after = { kind: 'loaded', items };
        update((current) => ({ ...current, tenantsAfter: { kind: 'loaded', items } }));
        return items;
      },
      (failure: unknown) => {
        if (!isAbort(failure) && !(failure instanceof AdminKeyRejectedError)) {
          after = { kind: 'failed' };
          update((current) => ({ ...current, tenantsAfter: { kind: 'failed' } }));
        }
        return null;
      },
    );

    // The tenants read when the key was entered may have failed or not have answered yet: then the lookup takes the
    // tenants from the read that follows this send. With a match in hand it doesn't wait for that read.
    let tenantIds = cachedIds;
    if (tenantIds.length === 0 && requestId !== null) {
      const items = await tenantsAfter;
      if (controller.signal.aborted) {
        return;
      }
      tenantIds = (items ?? []).filter((t) => t.keyPrefix === keyPrefix).map((t) => t.id);
    }

    if (requestId === null || tenantIds.length === 0 || (code !== null && unloggedCodes.has(code))) {
      const reason =
        code !== null && unloggedCodes.has(code)
          ? 'Weir writes no log row for this refusal: it happens before metering and is counted in metrics only.'
          : requestId === null
            ? 'The response carried no request id.'
            : 'No tenant in /admin/tenants matches this key’s prefix.';
      setRun({ ...done, browserMs, log: { kind: 'none', reason }, tenantsAfter: after });
      return;
    }

    setRun({ ...done, browserMs, log: { kind: 'loading' }, tenantsAfter: after });
    let log: LogState;
    try {
      // The row is written before the response returns (SPEC §5.6), so one lookup is enough.
      const row = await findLogRow(requestId, tenantIds, controller.signal);
      log = row === null ? { kind: 'none', reason: 'No log row found for this request id.' } : { kind: 'found', row };
    } catch (failure) {
      if (isAbort(failure) || failure instanceof AdminKeyRejectedError) {
        return;
      }
      log = { kind: 'failed', message: failure instanceof Error ? failure.message : 'Loading the log row failed.' };
    }
    update((current) => ({ ...current, log }));
  }

  function onPromptKeyDown(event: KeyboardEvent<HTMLTextAreaElement>) {
    if (event.key === 'Enter' && (event.metaKey || event.ctrlKey)) {
      event.preventDefault();
      void submit();
    }
  }

  const tenant = candidates.length === 1 ? candidates[0] : undefined;
  const aliases = keyState.kind === 'ready' ? keyState.aliases : [];
  const canSend = keyState.kind === 'ready' && alias !== '' && prompt.trim().length > 0 && run.kind !== 'sending';

  return (
    <section className="view" aria-labelledby="playground-title">
      <div className="view-header">
        <div className="view-heading">
          <h1 id="playground-title" className="view-title">
            Playground
          </h1>
          <span className="muted small">One chat completion through the gateway, with a tenant&apos;s key</span>
        </div>
      </div>

      {chaosEnabled && (
        <p className="callout callout-info">
          <strong>See a fallback:</strong> on the{' '}
          <a className="link" href="#chaos">
            Chaos
          </a>{' '}
          tab, switch <code>mock</code> to <code>server_error</code>, then send here with <code>local-fallback</code>.
          The answer comes from <code>mock-b</code> after 2 attempts.
        </p>
      )}

      <div className="playground">
        <form
          className="panel playground-form"
          aria-label="Chat completion"
          onSubmit={(event) => {
            event.preventDefault();
            void submit();
          }}
        >
          <div className="field">
            <label className="field-label" htmlFor="tenant-key">
              Tenant key
            </label>
            <input
              id="tenant-key"
              className="input mono"
              type="password"
              placeholder="wr_…"
              autoComplete="off"
              spellCheck={false}
              value={tenantKey}
              onChange={(event) => {
                setTenantKey(event.target.value);
              }}
              aria-invalid={keyState.kind === 'malformed' || keyState.kind === 'rejected'}
              aria-describedby="tenant-key-status"
            />
            <KeyStatus id="tenant-key-status" state={keyState} tenant={tenant} matches={candidates.length} />
          </div>

          <div className="field">
            <label className="field-label" htmlFor="alias">
              Alias
            </label>
            <select
              id="alias"
              className="input select"
              value={alias}
              disabled={aliases.length === 0}
              onChange={(event) => {
                setAlias(event.target.value);
              }}
            >
              {aliases.length === 0 && <option value="">{keyState.kind === 'ready' ? 'No aliases' : '—'}</option>}
              {aliases.map((name) => (
                <option key={name} value={name}>
                  {name}
                </option>
              ))}
            </select>
            <span className="hint">From GET /v1/models: the aliases this tenant may use.</span>
          </div>

          <div className="field">
            <label className="field-label" htmlFor="prompt">
              Prompt
            </label>
            <textarea
              id="prompt"
              className="input textarea"
              rows={5}
              placeholder="Ask something…"
              value={prompt}
              onChange={(event) => {
                setPrompt(event.target.value);
              }}
              onKeyDown={onPromptKeyDown}
            />
            <div className="examples" role="group" aria-label="Example prompts">
              {examplePrompts.map((example) => (
                <button
                  key={example}
                  type="button"
                  className="chip"
                  onClick={() => {
                    setPrompt(example);
                  }}
                >
                  {example}
                </button>
              ))}
            </div>
          </div>

          <div className="playground-actions">
            <span className="hint">
              Answers are capped at {playgroundMaxCompletionTokens} tokens. Nothing you type here is stored.
            </span>
            <button className="button button-primary" type="submit" disabled={!canSend}>
              {run.kind === 'sending' ? 'Sending…' : 'Send'}
            </button>
          </div>
        </form>

        <Result run={run} dashboardUrl={dashboardUrl} allowedAliases={aliases} />
      </div>
    </section>
  );
}

function KeyStatus({
  id,
  state,
  tenant,
  matches,
}: {
  id: string;
  state: KeyState;
  tenant: TenantRow | undefined;
  matches: number;
}) {
  switch (state.kind) {
    case 'empty':
      return (
        <span id={id} className="hint">
          From <code>tenants create</code>. Kept in this page only.
        </span>
      );
    case 'malformed':
      return (
        <span id={id} className="field-error">
          A Weir key starts with <code>wr_</code> followed by 32 characters.
        </span>
      );
    case 'checking':
      return (
        <span id={id} className="hint" role="status">
          Checking the key…
        </span>
      );
    case 'unreachable':
      return (
        <span id={id} className="field-error" role="alert">
          The gateway could not be reached.
        </span>
      );
    case 'rejected':
      return (
        <span id={id} className="field-error" role="alert">
          {state.explanation.title}. {state.explanation.detail}
        </span>
      );
    case 'ready':
      return (
        <span id={id} className="hint key-tenant" role="status">
          <span className="badge badge-ok">key ok</span>
          {tenant !== undefined ? (
            <span>
              Tenant <strong>{tenant.name}</strong> · {formatInteger(tenant.rpmLimit)} RPM ·{' '}
              {formatInteger(tenant.remainingTokens)} tokens left today
            </span>
          ) : matches > 1 ? (
            <span>{matches} tenants share this key prefix.</span>
          ) : null}
        </span>
      );
  }
}

function Result({
  run,
  dashboardUrl,
  allowedAliases,
}: {
  run: RunState;
  dashboardUrl: string | null;
  allowedAliases: string[];
}) {
  if (run.kind === 'idle') {
    return (
      <div className="panel playground-result empty">
        <p>The answer and what happened behind it show up here.</p>
        <p className="muted small">Provider, attempts, fallback, budget, billed tokens, cost, latency and the trace.</p>
      </div>
    );
  }
  if (run.kind === 'sending') {
    return (
      <div className="panel playground-result empty" role="status">
        <p>Waiting for the gateway…</p>
      </div>
    );
  }
  if (run.kind === 'unreachable') {
    return (
      <div className="panel playground-result">
        <p className="callout callout-error" role="alert">
          The gateway could not be reached. Is the AppHost running?
        </p>
      </div>
    );
  }

  const { outcome } = run;
  const budget = budgetAfter(run);
  return (
    <div className="playground-result">
      {outcome.kind === 'completion' ? (
        <section className="panel answer" aria-labelledby="answer-title">
          <h2 id="answer-title" className="panel-title">
            Answer
          </h2>
          {outcome.text === null || outcome.text === '' ? (
            <p className="muted">The provider returned no text.</p>
          ) : (
            <p className="answer-text">{outcome.text}</p>
          )}
          {outcome.finishReason === 'length' && (
            <p className="hint">Cut off at the {playgroundMaxCompletionTokens}-token cap.</p>
          )}
        </section>
      ) : (
        <ErrorPanel
          explanation={explainError({
            status: outcome.status,
            error: outcome.error,
            retryAfterSeconds: outcome.headers.retryAfterSeconds,
            alias: run.alias,
            allowedAliases,
            estimatedTokens: run.log.kind === 'found' ? run.log.row.estimatedTokens : null,
            remainingTokens: budget.source === 'tenants' ? budget.remaining : null,
          })}
          status={outcome.status}
          code={outcome.error.code}
          message={outcome.error.message}
        />
      )}
      <BehindTheScenes
        outcome={outcome}
        headers={outcome.headers}
        budget={budget}
        log={run.log}
        browserMs={run.browserMs}
        dashboardUrl={dashboardUrl}
      />
    </div>
  );
}

type BudgetFigure = { source: 'header' | 'tenants'; remaining: number } | { source: 'loading' } | { source: 'unknown' };

/**
 * What the tenant has left after the request: `x-weir-budget-remaining` on a 2xx (after settlement); otherwise the
 * tenant's `remainingTokens` from /admin/tenants read right after the request. The tenant is the log row's, or the only
 * one with the key's prefix.
 */
function budgetAfter(run: Extract<RunState, { kind: 'done' }>): BudgetFigure {
  const fromHeader = run.outcome.headers.budgetRemaining;
  if (fromHeader !== null) {
    return { source: 'header', remaining: fromHeader };
  }
  const after = run.tenantsAfter;
  if (after.kind !== 'loaded') {
    return { source: after.kind === 'loading' ? 'loading' : 'unknown' };
  }
  const rowTenantId = run.log.kind === 'found' ? run.log.row.tenantId : null;
  const matches =
    rowTenantId !== null
      ? after.items.filter((t) => t.id === rowTenantId)
      : after.items.filter((t) => t.keyPrefix === run.keyPrefix);
  const tenant = matches.length === 1 ? matches[0] : undefined;
  if (tenant === undefined) {
    return { source: matches.length > 1 && run.log.kind === 'loading' ? 'loading' : 'unknown' };
  }
  return { source: 'tenants', remaining: tenant.remainingTokens };
}

const budgetTitles: Record<BudgetFigure['source'], string> = {
  header: 'From x-weir-budget-remaining, after the request was settled.',
  tenants:
    'From /admin/tenants, read right after the request: Weir sends x-weir-budget-remaining only with a successful answer.',
  loading: 'Reading the tenant’s budget…',
  unknown: 'Unknown: the tenant behind this key couldn’t be read from /admin/tenants.',
};

function ErrorPanel({
  explanation,
  status,
  code,
  message,
}: {
  explanation: ErrorExplanation;
  status: number;
  code: string | null;
  message: string | null;
}) {
  return (
    <section className={`panel error-panel error-panel-${explanation.tone}`} role="alert" aria-labelledby="error-title">
      <div className="error-heading">
        <span className={`badge badge-${explanation.tone}`}>
          <span className="mono">{status}</span>
          {code !== null && <span>&nbsp;{code}</span>}
        </span>
        <h2 id="error-title" className="panel-title">
          {explanation.title}
        </h2>
      </div>
      <p>{explanation.detail}</p>
      {message !== null && <p className="muted small">Gateway message: {message}</p>}
    </section>
  );
}

function BehindTheScenes({
  outcome,
  headers,
  budget,
  log,
  browserMs,
  dashboardUrl,
}: {
  outcome: ChatOutcome;
  headers: WeirHeaders;
  budget: BudgetFigure;
  log: LogState;
  browserMs: number;
  dashboardUrl: string | null;
}) {
  const row = log.kind === 'found' ? log.row : null;
  const provider = headers.provider ?? row?.provider ?? null;
  const model = headers.model ?? row?.model ?? null;
  const attempts = headers.attempts ?? row?.attempts ?? null;
  const fallbackUsed = row?.fallbackUsed ?? (attempts !== null ? attempts > 1 : null);
  const tokens = row === null ? null : billedTokens(row);
  const cost = row === null ? null : costCell(row);
  const tone = outcome.kind === 'completion' ? 'ok' : outcome.status >= 500 ? 'error' : 'warning';
  const fromLog = log.kind === 'loading' ? '…' : '—';
  const requestId = headers.requestId;

  return (
    <section className="panel behind" aria-labelledby="behind-title">
      <h2 id="behind-title" className="panel-title">
        Behind the scenes
      </h2>
      {fallbackUsed === true && provider !== null && (
        <p className="callout callout-warning">
          The first target failed, so Weir fell back: <strong>{provider}</strong> answered on attempt {attempts ?? '?'}.
        </p>
      )}
      <dl className="facts">
        <Fact label="Status">
          <span className={`badge badge-${tone}`}>
            <span className="mono">{outcome.status}</span>
            {outcome.kind === 'error' && outcome.error.code !== null && <span>&nbsp;{outcome.error.code}</span>}
          </span>
        </Fact>
        <Fact label="Provider / model">
          {provider === null ? (
            '—'
          ) : (
            <span className="provider">
              <span>{provider}</span>
              {model !== null && (
                <span className="mono muted small" title={model}>
                  {model}
                </span>
              )}
            </span>
          )}
        </Fact>
        <Fact label="Attempts" mono>
          {attempts ?? '—'}
        </Fact>
        <Fact label="Fallback">
          {fallbackUsed === null ? (
            '—'
          ) : fallbackUsed ? (
            <span className="badge badge-warning">fallback used</span>
          ) : (
            'no'
          )}
        </Fact>
        <Fact label="Budget left today" mono title={budgetTitles[budget.source]}>
          {'remaining' in budget
            ? `${formatInteger(budget.remaining)} tokens`
            : budget.source === 'loading'
              ? '…'
              : '—'}
        </Fact>
        <Fact label="Tokens billed" sub="in / out" mono title={tokens?.title ?? ''}>
          {tokens?.text ?? fromLog}
        </Fact>
        <Fact label="Cost" mono title={cost?.title ?? ''}>
          {cost?.text ?? fromLog}
        </Fact>
        <Fact
          label="Latency"
          sub={row === null ? 'in the browser' : 'in the gateway'}
          mono
          title={`Round trip in the browser: ${formatLatency(browserMs)}.`}
        >
          {formatLatency(row?.latencyMs ?? browserMs)}
        </Fact>
        <Fact label="Request id" wide>
          {requestId === null ? (
            '—'
          ) : (
            <span className="request-cell">
              <span className="mono request-id">{requestId}</span>
              <CopyButton value={requestId} />
              {dashboardUrl !== null && (
                <a
                  className="link trace-link"
                  href={traceUrl(dashboardUrl, requestId)}
                  target="_blank"
                  rel="noreferrer"
                  aria-label={`Open trace ${requestId} in the dashboard`}
                >
                  Trace <ExternalIcon />
                </a>
              )}
            </span>
          )}
        </Fact>
      </dl>
      <LogNote log={log} dashboardUrl={dashboardUrl} />
    </section>
  );
}

function Fact({
  label,
  sub,
  mono = false,
  wide = false,
  title,
  children,
}: {
  label: string;
  sub?: string;
  mono?: boolean;
  wide?: boolean;
  title?: string;
  children: ReactNode;
}) {
  return (
    <div className={wide ? 'fact fact-wide' : 'fact'}>
      <dt className="control-label">
        {label}
        {sub !== undefined && <span className="th-hint"> {sub}</span>}
      </dt>
      <dd className={mono ? 'mono' : undefined} title={title === '' ? undefined : title}>
        {children}
      </dd>
    </div>
  );
}

function LogNote({ log, dashboardUrl }: { log: LogState; dashboardUrl: string | null }) {
  if (log.kind === 'found') {
    return (
      <p className="hint">
        Headers: provider, model, attempts, budget, request id. Log row (<code>/admin/requests</code>): tokens, cost,
        fallback, latency.
        {dashboardUrl === null && ' No trace link: the dashboard address is unknown.'}
      </p>
    );
  }
  if (log.kind === 'loading') {
    return (
      <p className="hint" role="status">
        Loading the log row…
      </p>
    );
  }
  if (log.kind === 'failed') {
    return (
      <p className="callout callout-error" role="alert">
        The log row couldn’t be loaded: {log.message}
      </p>
    );
  }
  return <p className="hint">{log.reason}</p>;
}
