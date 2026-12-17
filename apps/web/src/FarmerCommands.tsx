import { useEffect, useRef, useState } from 'react';
import { api, ApiError, errorMessage } from './api';
import { newRequest, type Envelope } from './captureWrite';

type Command = { path: string; method: 'POST' | 'PUT'; request: Envelope<Record<string, unknown>> & { expectedVersion: number } };
function stored(key: string): Command | null { try { const v = JSON.parse(sessionStorage.getItem(key) || 'null') as Command | null; return v?.request?.clientOperationId && v.path ? v : null; } catch { return null; } }
export function useFarmerCommand(scope: string, onComplete: () => void) {
  const key = `grainledger:farmer-command:${scope}`;
  const [pending, setPending] = useState<Command | null>(() => stored(key)); const [busy, setBusy] = useState(false); const [error, setError] = useState(''); const sending = useRef(false);
  async function execute<T>(path: string, payload: Record<string, unknown>, expectedVersion = 0, method: 'POST' | 'PUT' = 'POST'): Promise<T | null> {
    if (sending.current) return null;
    if (pending && (pending.path !== path || pending.method !== method)) { setError('Retry the pending operation before starting another change.'); return null; }
    const op = pending ?? { path, method, request: { ...newRequest(payload), expectedVersion } };
    sending.current = true; setBusy(true); setError(''); setPending(op);
    // Invitation secrets stay in memory, not browser persistent storage.
    if (!('token' in op.request.payload)) { try { sessionStorage.setItem(key, JSON.stringify(op)); } catch { /* In-memory retry remains. */ } }
    try {
      const result = await api<T>(op.path, { method: op.method, body: JSON.stringify(op.request) });
      try { sessionStorage.removeItem(key); } catch { /* No accounting state is stored here. */ }
      setPending(null); onComplete(); return result;
    } catch (e) {
      setError(errorMessage(e));
      if (e instanceof ApiError && ([400, 403, 404, 412, 422].includes(e.status) || e.status === 409 && e.code !== 'OPERATION_CONFLICT')) { setPending(null); try { sessionStorage.removeItem(key); } catch { /* Optional storage. */ } }
      return null;
    } finally { sending.current = false; setBusy(false); }
  }
  return { execute, pending, busy, error, feedback: <>{error && <p className="notice error" role="alert">{error}</p>}{pending && !busy && <p className="notice pending">A save outcome is uncertain. <button type="button" onClick={() => void execute(pending.path, pending.request.payload, pending.request.expectedVersion, pending.method)}>Retry pending operation</button> sends the same command.</p>}</> };
}

export function FarmerInvitationAccept({ userId, onAccepted, initialToken = '' }: { userId: string; onAccepted: () => void; initialToken?: string }) {
  const [token, setToken] = useState(initialToken); const [accepted, setAccepted] = useState(false);
  useEffect(() => { if (initialToken) setToken(initialToken); }, [initialToken]);
  const cmd = useFarmerCommand(`${userId}:accept`, () => { setToken(''); setAccepted(true); });
  return <section className="panel"><h2>Accept farmer invitation</h2><p>Use the one-time invitation supplied by the purchasing officer. Sign in with the email address that was invited.</p>{cmd.feedback}{accepted ? <p role="status">Invitation accepted. <button onClick={onAccepted}>Refresh workspace access</button> If your session expired, sign in again.</p> : <form onSubmit={e => { e.preventDefault(); void cmd.execute('/api/farmer-access/invitations/accept', { token: token.trim() }); }}><label>Invitation token<input type="password" autoComplete="off" value={token} onChange={e => setToken(e.target.value)} required disabled={cmd.busy || !!cmd.pending} /></label><button disabled={cmd.busy || !token.trim()}>Accept invitation</button></form>}</section>;
}
