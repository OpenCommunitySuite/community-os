import { useRef, useState, type FormEvent } from 'react';
import { createRoot } from 'react-dom/client';
import { catalogFor } from './locale';
import { LocalePicker, useDocumentLocale, useLocale } from './locale-picker';
import { platformCopy } from './platform-copy';

type ResultMessage = 'requestAccepted' | 'recoverySucceeded' | 'recoveryRejected' |
  'passwordTooShort' | 'loginRejected' | 'signedIn' | 'signedOut' | 'failed';
type Result = { message?: ResultMessage; status?: number; details?: unknown };

type Created = { reservation: { communityId: string; operationId: string } };

function App() {
  const { locale, chooseLocale } = useLocale();
  const { lang, copy: t } = catalogFor(platformCopy, locale);
  useDocumentLocale(lang, t.title);
  const forms = useRef<HTMLFieldSetElement>(null);
  const [requestId, setRequestId] = useState<string>(() => crypto.randomUUID());
  const [community, setCommunity] = useState('');
  const [operation, setOperation] = useState('');
  const [result, setResult] = useState<Result>();
  const [busy, setBusy] = useState(false);

  async function call<T>(path: string, method = 'GET', body?: object): Promise<T | null> {
    setBusy(true);
    try {
      const headers: Record<string, string> = { 'Content-Type': 'application/json' };
      if (method !== 'GET') {
        const csrf = await fetch('/platform/csrf', { cache: 'no-store' });
        if (!csrf.ok) throw new Error();
        headers['X-Platform-CSRF'] = (await csrf.json()).token;
      }

      const response = await fetch('/platform' + path, {
        method, headers, body: body === undefined ? undefined : JSON.stringify(body),
      });
      const status = response.status;
      if (path === '/recovery-request' && status === 202) {
        setResult({ message: 'requestAccepted' });
        return null;
      }
      if (path === '/recover' && (status === 204 || status === 400)) {
        setResult({ message: status === 204 ? 'recoverySucceeded' : 'recoveryRejected' });
        return null;
      }
      if (!response.ok) {
        setResult({ status, message: path === '/login' && status === 401 ? 'loginRejected' : 'failed' });
        return null;
      }
      const data: unknown = response.headers.get('content-type')?.includes('application/json')
        ? await response.json() : undefined;
      const message = path === '/login' ? 'signedIn' : path === '/logout' ? 'signedOut' : undefined;
      setResult({ status, message, details: data });
      return (data as T | undefined) ?? null;
    } catch {
      setResult({ message: 'failed' });
      return null;
    } finally {
      setBusy(false);
    }
  }

  function signIn(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const form = event.currentTarget;
    const input = new FormData(form);
    const password = input.get('password');
    (form.elements.namedItem('password') as HTMLInputElement).value = '';
    void call('/login', 'POST', { login: input.get('login'), password });
  }

  function recover(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const form = event.currentTarget;
    const input = new FormData(form);
    const password = form.elements.namedItem('newPassword') as HTMLInputElement;
    if (password.value.length < 15) {
      setResult({ message: 'passwordTooShort' });
      password.focus();
      return;
    }

    const newPassword = password.value;
    form.reset();
    void call('/recover', 'POST', {
      login: input.get('login'), code: input.get('code')?.toString().trim(), newPassword,
    });
  }

  async function create(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const input = new FormData(event.currentTarget);
    const data = await call<Created>('/communities', 'POST', {
      requestId, administratorAccountId: input.get('administrator'), displayName: input.get('displayName'),
    });
    if (data) {
      setCommunity(data.reservation.communityId);
      setOperation(data.reservation.operationId);
    }
  }

  const communityPath = '/communities/' + encodeURIComponent(community.trim());

  return <>
    <LocalePicker label={t.language} locale={locale} onChange={chooseLocale} />
    <h1>{t.title}</h1>
    <fieldset ref={forms} disabled={busy}>
      <form id="login" onSubmit={signIn}>
        <label>{t.login} <input id="account-login" name="login" required maxLength={128} autoComplete="username" /></label>
        <label>{t.password} <input id="code" name="password" type="password" required maxLength={256} autoComplete="current-password" /></label>
        <button>{t.signIn}</button>
      </form>
      <form id="recovery-request" onSubmit={event => {
        event.preventDefault();
        const input = new FormData(event.currentTarget);
        void call('/recovery-request', 'POST', { login: input.get('login') });
      }}>
        <label>{t.login} <input name="login" required maxLength={128} autoComplete="username" /></label>
        <button>{t.requestCode}</button>
      </form>
      <form id="recover" onSubmit={recover}>
        <fieldset>
          <legend>{t.recovery}</legend>
          <label>{t.login} <input name="login" required maxLength={128} autoComplete="username" /></label>
          <label>{t.code} <input name="code" type="password" required maxLength={64} autoComplete="one-time-code" /></label>
          <label>{t.newPassword} <input name="newPassword" type="password" required maxLength={256} autoComplete="new-password" /></label>
          <button>{t.reset}</button>
        </fieldset>
      </form>
      <button id="logout" type="button" onClick={() => {
        forms.current?.querySelectorAll<HTMLInputElement>('input[type="password"]').forEach(input => {
          input.value = '';
        });
        void call('/logout', 'POST');
      }}>{t.signOut}</button>
      <form id="create" onSubmit={create}>
        <fieldset>
          <legend>{t.setup}</legend>
          <label>{t.name} <input id="displayName" name="displayName" required maxLength={150} /></label>
          <label>{t.administrator} <input id="administratorAccountId" name="administrator" required /></label>
          <label>{t.request} <input id="requestId" value={requestId} required onChange={event => setRequestId(event.target.value)} /></label>
          <button>{t.create}</button>
          <button type="button" onClick={() => setRequestId(crypto.randomUUID())}>{t.newRequest}</button>
        </fieldset>
      </form>
      <fieldset>
        <legend>{t.check}</legend>
        <label>{t.community} <input id="community" value={community} onChange={event => setCommunity(event.target.value)} /></label>
        <label>{t.operation} <input id="operation" value={operation} onChange={event => setOperation(event.target.value)} /></label>
        <button id="assignment" type="button" onClick={() => void call(communityPath + '/assignment')}>{t.assignment}</button>
        <button id="events" type="button" onClick={() => void call(communityPath + '/events')}>{t.events}</button>
        <button id="revoke" type="button" onClick={() => void call(communityPath + '/operations/' + encodeURIComponent(operation.trim()) + '/revoke', 'POST')}>{t.revoke}</button>
      </fieldset>
    </fieldset>
    <output id="result" aria-live="polite">
      {result?.status}
      {result?.message && <>{result.status && ' '}{t[result.message] ?? t.failed}</>}
      {result?.details !== undefined && result.details !== null &&
        <>{'\n'}{JSON.stringify(result.details, null, 2)}</>}
    </output>
  </>;
}

createRoot(document.getElementById('root')!).render(<App />);
