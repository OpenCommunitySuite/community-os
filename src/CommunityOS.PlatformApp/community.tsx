import { FormEvent, useEffect, useRef, useState } from 'react';
import { createRoot } from 'react-dom/client';
import { ImportPreparation } from './importPreparation';
import { ImportApproval } from './importApproval';
import { OwnershipCorrection } from './ownershipCorrection';
import { Electricity } from './electricity';
import { Water } from './water';
import { Billing } from './billing';
import { Budgets } from './budgets';
import { Expenses } from './expenses';
import { WaterChargePreview } from './water-charge-preview';
import { OneOff } from './one-off';
import { Payments, type PaymentWorkspace } from './payments';
import { Bank } from './bank';
import { FinanceHelp } from './finance-help';
import { catalogFor } from './locale';
import { LocalePicker, useDocumentLocale, useLocale } from './locale-picker';
import { registerCopy } from './register-copy';

type Community = { id: string; name: string; canRead: boolean; canAdd: boolean; canPrepareImport: boolean;
  canApproveImport: boolean; canCorrectOwnership: boolean; canReadElectricity: boolean;
  canSetupElectricity: boolean; canRecognizeElectricity: boolean; canReplaceElectricity: boolean;
  canSetupCommonElectricity: boolean; canPublishElectricityTopology: boolean;
  canReadWater: boolean; canSetupWater: boolean; canRecognizeWater: boolean; canReplaceWater: boolean; canVerifyWater: boolean;
  canReadBilling: boolean; canPostBilling: boolean;
  canRecalculateBilling: boolean; canPostOneOff: boolean; canRecordPayment: boolean; canAllocatePayment: boolean; canAcceptCash: boolean;
  canImportBank: boolean; canRecognizeBank: boolean; canReallocatePayment: boolean; canCorrectPayment: boolean;
  canRecognizeOverpayment: boolean; canManageAdvance: boolean; canRegisterBudget: boolean; canRecognizeExpense: boolean; canAllocateExpense: boolean };
type Entry = { plotId: string; plotNumber: string; accountId: string; accountNumber: string } &
  ({ ownerId: string; ownerName: string; ownershipRevision: string } |
    { ownerId: null; ownerName: null; ownershipRevision: null });
type OwnerMode = 'new' | 'existing' | 'unknown';

function Register() {
  const paymentWorkspace = useRef<PaymentWorkspace>(null);
  const [communities, setCommunities] = useState<Community[]>([]);
  const [selected, setSelected] = useState('');
  const activeCommunity = useRef('');
  const [entries, setEntries] = useState<Entry[]>([]);
  const [ownerMode, setOwnerMode] = useState<OwnerMode>('new');
  const { locale, chooseLocale } = useLocale();
  const { lang, copy } = catalogFor(registerCopy, locale);
  useDocumentLocale(lang, copy.heading);
  const [query, setQuery] = useState('');
  const [message, setMessage] = useState<keyof typeof registerCopy.uk>();
  const [pending, setPending] = useState(false);
  const [historyPlot, setHistoryPlot] = useState('');
  const community = communities.find(item => item.id === selected);
  const owners = [...new Map(entries.flatMap(entry => entry.ownerId === null ? [] : [[entry.ownerId, entry] as const])).values()];
  const needle = query.trim().toLowerCase();
  const visibleEntries = entries.filter(entry => [entry.plotNumber, entry.accountNumber, entry.ownerName]
    .some(value => value?.toLowerCase().includes(needle)));

  useEffect(() => {
    fetch('/community/register/communities').then(async response => {
      if (response.status === 401) {
        setMessage('signIn');
        return;
      }
      if (!response.ok) throw new Error();
      const available: Community[] = await response.json();
      setCommunities(available);
      if (available.length === 0) setMessage('noAccess');
    }).catch(() => setMessage('communitiesFailed'));
  }, []);

  async function read(item: Community) {
    if (!item.canRead) return;
    const response = await fetch('/community/register/' + item.id);
    if (activeCommunity.current !== item.id) return;
    if (!response.ok) {
      setEntries([]);
      setMessage('accessFailed');
      return;
    }
    const records = await response.json();
    if (activeCommunity.current === item.id) setEntries(records);
  }

  async function select(id: string) {
    activeCommunity.current = id;
    setSelected(id);
    setHistoryPlot('');
    setEntries([]);
    setOwnerMode('new');
    setQuery('');
    setMessage(undefined);
    const item = communities.find(candidate => candidate.id === id);
    if (!item) return;
    setPending(true);
    try {
      await read(item);
    } catch {
      setMessage('readFailed');
    } finally {
      setPending(false);
    }
  }

  async function add(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!community?.canAdd || pending) return;
    const form = event.currentTarget;
    const data = new FormData(form);
    setPending(true);
    setMessage(undefined);
    try {
      const csrf = await fetch('/platform/csrf');
      if (!csrf.ok) throw new Error();
      const { token } = await csrf.json();
      const response = await fetch('/community/register/' + community.id, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', 'X-Platform-CSRF': token },
        body: JSON.stringify({ ...Object.fromEntries(data), ...(ownerMode === 'unknown' && { ownerUnknown: true }) }),
      });
      if (response.ok) {
        form.reset();
        setOwnerMode('new');
        setQuery('');
        setMessage('added');
        await read(community);
      } else if (response.status === 409) {
        setMessage('conflict');
      } else if (response.status === 403) {
        setMessage('forbidden');
      } else {
        setMessage('invalid');
      }
    } catch {
      setMessage('requestFailed');
    } finally {
      setPending(false);
    }
  }

  return <>
    <section lang={lang}>
    <h1>{copy.heading}</h1>
    <LocalePicker label={copy.language} locale={locale} onChange={chooseLocale} />
    <p><a href="/platform/">{copy.signInLink}</a></p>
    {communities.length > 0 && <label>{copy.community}{' '}
      <select value={selected} disabled={pending} onChange={event => void select(event.target.value)}>
        <option value="">{copy.chooseCommunity}</option>
        {communities.map(item => <option key={item.id} value={item.id}>{item.name}</option>)}
      </select>
    </label>}
    {community?.canRead && <>
    <p><label>{copy.search}{' '}
      <input type="search" value={query} onChange={event => setQuery(event.target.value)} />
    </label></p>
    <table>
      <thead><tr><th>{copy.plot}</th><th>{copy.owner}</th><th>{copy.account}</th><th>{copy.history}</th></tr></thead>
      <tbody>{visibleEntries.map(entry => <tr key={entry.plotId}>
        <td>{entry.plotNumber}</td><td>{entry.ownerName ?? copy.unknown}</td><td>{entry.accountNumber}</td>
        <td>{entry.ownerId !== null && <button type="button" onClick={() => setHistoryPlot(entry.plotId)}
          aria-label={copy.plotHistory + ' ' + entry.plotNumber}>{copy.open}</button>}</td>
      </tr>)}</tbody>
    </table></>}
    {community?.canRead && entries.map(entry => entry.ownerId !== null && entry.plotId === historyPlot &&
      <div key={community.id + ':' + entry.plotId} lang="uk"><OwnershipCorrection community={community.id}
        entry={entry} canCorrect={community.canCorrectOwnership} refresh={() => read(community)} /></div>)}
    {community && (community.canAdd || community.canRead) && <details>
      <summary>{copy.help}</summary>
      <h2>{copy.guide}</h2>
      <ol>{copy.steps.map((step, index) => <li key={index}>{step}</li>)}</ol>
      <p>{copy.languageHelp}</p>
    </details>}
    {community?.canAdd && <form onSubmit={event => void add(event)}>
      <fieldset disabled={pending}>
        <legend>{copy.addTitle}</legend>
        <label>{copy.plotNumber} <input name="plotNumber" maxLength={128} required /></label>{' '}
        <label>{copy.accountNumber} <input name="accountNumber" maxLength={128} required /></label>{' '}
        <label>{copy.owner} <select value={ownerMode} onChange={event => setOwnerMode(event.target.value as OwnerMode)}>
          <option value="new">{copy.newOwner}</option>
          <option value="existing" disabled={owners.length === 0}>{copy.existingOwner}</option>
          <option value="unknown">{copy.unknown}</option>
        </select></label>{' '}
        {ownerMode === 'existing' && <label>{copy.existingOwner} <select name="ownerId" defaultValue="" required>
              <option value="">{copy.chooseOwner}</option>
              {owners.map(owner => <option key={owner.ownerId} value={owner.ownerId}>
                {owner.ownerName} · {owner.plotNumber}
              </option>)}
            </select></label>}{' '}
        {ownerMode === 'new' && <label>{copy.ownerName} <input name="ownerName" maxLength={256} required /></label>}{' '}
        <button>{copy.add}</button>
      </fieldset>
    </form>}
    <p role="status">{message && (copy[message] ?? copy.requestFailed)}</p>
    </section>
    <div lang="uk">
    {community?.canPrepareImport && <ImportPreparation key={community.id} community={community.id} />}
    {community?.canApproveImport && <ImportApproval key={community.id} community={community.id} />}
    {community?.canReadElectricity && <Electricity key={community.id} community={community.id}
      canSetup={community.canSetupElectricity} canRecognize={community.canRecognizeElectricity}
      canReplace={community.canReplaceElectricity} canSetupCommon={community.canSetupCommonElectricity}
      canPublishTopology={community.canPublishElectricityTopology} />}
    {community?.canReadWater && <Water key={'water:' + community.id} community={community.id}
      canSetup={community.canSetupWater} canRecognize={community.canRecognizeWater} canReplace={community.canReplaceWater}
      canVerify={community.canVerifyWater} />}
    {community?.canReadBilling && <FinanceHelp key={'finance-help:' + community.id}>
      <Billing key={'billing:' + community.id} community={community.id}
        openStatement={async account => {
          if (paymentWorkspace.current) await paymentWorkspace.current.openStatement(account);
        }}
        canPost={community.canPostBilling} canRecalculate={community.canRecalculateBilling} />
      <OneOff key={'one-off:' + community.id} community={community.id} canPost={community.canPostOneOff} />
      <Budgets key={'budgets:' + community.id} community={community.id}
        canRegister={community.canRegisterBudget} />
      <Expenses key={'expenses:' + community.id} community={community.id}
        canRecognize={community.canRecognizeExpense} canAllocate={community.canAllocateExpense} />
      <WaterChargePreview key={'water-charge:' + community.id} endpoint={'/community/billing/' + community.id} />
      <Payments ref={paymentWorkspace} key={'payments:' + community.id} community={community.id}
        communityName={community.name}
        canRecord={community.canRecordPayment} canAllocate={community.canAllocatePayment} canAcceptCash={community.canAcceptCash}
        canReallocate={community.canReallocatePayment} canCorrect={community.canCorrectPayment}
        canRecognizeOverpayment={community.canRecognizeOverpayment} canManageAdvance={community.canManageAdvance} />
      <Bank key={'bank:' + community.id} community={community.id}
        canImport={community.canImportBank} canRecognize={community.canRecognizeBank} />
    </FinanceHelp>}
    </div>
  </>;
}

createRoot(document.getElementById('root')!).render(<Register />);
