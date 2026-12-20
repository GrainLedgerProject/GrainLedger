import { FarmerWorkspace } from './FarmerWorkspace';
import { FarmerInvitationAccept } from './FarmerCommands';
import { useEffect, useState, type FormEvent } from 'react';
import { api, ApiError, clearLocalSession, errorMessage, roleLabel, type User } from './api';
import { AdminWorkspace, type AdminSection } from './AdminWorkspace';
import { Farmers } from './Farmers';
import { PlotDetail } from './PlotDetail';
import { PlotSeasonDetail } from './PlotSeasonDetail';
import { SprayDeclarations, SprayDetail } from './Spray';
import { Procurements, ProcurementDetail, SourceLotDetail, type IntakeListState } from './Procurement';
import { ProcurementForm } from './ProcurementForm';
import { LabReports } from './LabReports';
import { SampleDetail, SampleList } from './Samples';
import { LedgerWorkspace, ledgerSections } from './LedgerWorkspace';
import { googleLoginError } from './auth-errors';
import { LocalAuth } from './LocalAuth';
import { MrlLookup } from './MrlLookup';
import { ExportOrders, initialExportListState, type ExportListState } from './ExportOrders';

import { CompanyResiduePolicies } from './CompanyResiduePolicies';
import { ResidueRuleMaintenance } from './ResidueRuleMaintenance';
import { ByproductVarietyPolicy } from './ByproductVarietyPolicy';
import { ExportAssessment } from './ExportAssessment';
type Tab = 'profile' | 'administration' | 'ledger' | 'farmers' | 'procurements' | 'samples' | 'lab' | 'mrl' | 'sprays' | 'export' | 'residue-policies' | 'admin-residue-policies' | 'export-assessment' | 'byproduct-mixing';
type FarmerInvitation = { token: string; email: string; name: string };
function readFarmerInvitation(): FarmerInvitation | null {
  if (!window.location.hash.startsWith('#farmer-invite=')) return null;
  try {
    const value = JSON.parse(decodeURIComponent(window.location.hash.slice('#farmer-invite='.length))) as FarmerInvitation;
    return /^[0-9A-F]{64}$/i.test(value.token) && value.email && value.name ? value : null;
  } catch { return null; }
}
function tabForPath(path: string): Tab {
  if (path.startsWith('/farmer-access')) return 'farmers';
  if (path.startsWith('/byproduct-mixing')) return 'byproduct-mixing';
  if (path.startsWith('/export-assessment')) return 'export-assessment';
  if (path.startsWith('/admin-residue-policies')) return 'admin-residue-policies';
  if (path.startsWith('/export/')) return 'export';
  if (path.startsWith('/mrl')) return 'mrl';
  if (path.startsWith('/lab-reports')) return 'lab';
  if (path.startsWith('/residue-policies')) return 'residue-policies';
  if (path === '/capture/spray-declarations' || path === '/capture/spray-declarations/') return 'sprays';
  if (path.startsWith('/capture/spray-declarations/') && window.history.state?.fromSprayList) return 'sprays';
  if (path.startsWith('/admin')) return 'administration';
  if (path.startsWith('/ledger')) return 'ledger';
  if (path.startsWith('/capture/procurements') || path.startsWith('/capture/source-lots/')) return 'procurements';
  if (path.startsWith('/capture/samples')) return 'samples';
  if (path.startsWith('/capture/')) return 'farmers';
  return 'profile';
}

export function App() {
  const [user, setUser] = useState<User | null>(null);
  const [farmerInvitation, setFarmerInvitation] = useState(readFarmerInvitation);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState('');
  const [tab, setTab] = useState<Tab>(tabForPath(window.location.pathname));
  const [path, setPath] = useState(window.location.pathname + window.location.search);
  const [signingOut, setSigningOut] = useState(false);
  const [exportReady, setExportReady] = useState(false);
  const [exportListState, setExportListState] = useState<ExportListState>(initialExportListState);
  const [intakeListState, setIntakeListState] = useState<IntakeListState>({ page: 1, receiptQuery: '', farmerId: '', from: '', to: '', sortBy: 'receivedAt', sortDirection: 'desc' });
  const [sprayListPage, setSprayListPage] = useState(1);

  async function loadSession() {
    setLoading(true);
    setError('');
    try { setUser(await api<User>('/api/auth/session')); }
    catch (e) { if (!(e instanceof ApiError && e.status === 401)) setError(errorMessage(e)); }
    finally { setLoading(false); }
  }

  useEffect(() => {
    if (window.location.hash.startsWith('#farmer-invite=')) window.history.replaceState(window.history.state, '', window.location.pathname + window.location.search);
    const invitationOpened = () => {
      if (!window.location.hash.startsWith('#farmer-invite=')) return;
      setFarmerInvitation(readFarmerInvitation());
      window.history.replaceState(window.history.state, '', window.location.pathname + window.location.search);
    };
    window.addEventListener('hashchange', invitationOpened);
    void loadSession();
    const expired = () => { setUser(null); setExportListState(initialExportListState); setTab('profile'); setPath('/'); window.history.replaceState({}, '', '/'); };
    window.addEventListener('session-ended', expired);
    const popped = () => {
      setPath(window.location.pathname + window.location.search);
      setTab(tabForPath(window.location.pathname));
    };
    window.addEventListener('popstate', popped);
    return () => { window.removeEventListener('session-ended', expired); window.removeEventListener('popstate', popped); window.removeEventListener('hashchange', invitationOpened); };
  }, []);

  useEffect(() => {
    if (!user?.permissions.includes('export-orders.read')) { setExportReady(false); return; }
    let active = true;
    void api<{ ready: boolean }>('/api/export-availability')
      .then(result => { if (active) setExportReady(result.ready); })
      .catch(() => { if (active) setExportReady(false); });
    return () => { active = false; };
  }, [user]);

  function openTab(next: Tab) {
    const nextPath = next === 'farmers' ? '/capture/farmers' : next === 'procurements' ? '/capture/procurements' : next === 'samples' ? '/capture/samples' : next === 'lab' ? '/lab-reports' : next === 'sprays' ? '/capture/spray-declarations' : next === 'ledger' ? '/ledger' : next === 'administration' ? '/admin' : next === 'mrl' ? '/mrl' : next === 'export' ? '/export/orders' : next === 'residue-policies' ? '/residue-policies' : next === 'admin-residue-policies' ? '/admin-residue-policies' : next === 'export-assessment' ? '/export-assessment' : next === 'byproduct-mixing' ? '/byproduct-mixing' : '/';
    window.history.pushState({}, '', nextPath);
    setTab(next);
  }

  function selectFarmer(id: string | null) {
    const nextPath = id ? `/capture/farmers/${encodeURIComponent(id)}` : '/capture/farmers';
    window.history.pushState({}, '', nextPath);
    setPath(nextPath);
    setTab('farmers');
  }

  function selectPlot(id: string) {
    const nextPath = `/capture/plots/${encodeURIComponent(id)}`;
    window.history.pushState({}, '', nextPath);
    setPath(nextPath);
    setTab('farmers');
  }

  function selectPlotSeason(id: string) {
    const nextPath = `/capture/plot-seasons/${encodeURIComponent(id)}`;
    window.history.pushState({}, '', nextPath);
    setPath(nextPath);
    setTab('farmers');
  }

  function selectSpray(id: string) {
    const nextPath = `/capture/spray-declarations/${encodeURIComponent(id)}`;
    window.history.pushState({}, '', nextPath); setPath(nextPath); setTab('farmers');
  }
  function selectSprayFromList(id: string) {
    const nextPath = `/capture/spray-declarations/${encodeURIComponent(id)}`;
    window.history.pushState({ fromSprayList: true }, '', nextPath); setPath(nextPath); setTab('sprays');
  }

  function openCapturePath(nextPath: string, nextTab: Tab) {
    window.history.pushState({}, '', nextPath); setPath(nextPath); setTab(nextTab);
  }
  function openExportPath(nextPath: string) { openCapturePath(nextPath, tabForPath(nextPath)); }
  function openAdminSection(section: AdminSection) {
    openCapturePath(section === 'people' ? '/admin' : `/admin/${section}`, 'administration');
  }

  async function logout(all = false) {
    setSigningOut(true);
    setError('');
    try {
      await api<void>(all ? '/api/auth/logout-all' : '/api/auth/logout', { method: 'POST' });
      clearLocalSession();
      setUser(null);
      setExportListState(initialExportListState);
      setTab('profile');
      setPath('/');
      window.history.replaceState({}, '', '/');
    } catch (e) { setError(errorMessage(e)); }
    finally { setSigningOut(false); }
  }

  const oauthError = googleLoginError(window.location.search);
  if (loading) return <div className="loading" role="status">Opening GrainLedger…</div>;

  if (!user) return <main className="login-layout">
    <section className="login-story">
      <Brand />
      <div><span className="eyebrow light">FROM FIELD TO SHIPMENT</span>
        <h1>Every grain.<br />Accounted for.</h1>
        <p>A shared record of the journey from harvest to export. One workspace for the people behind it.</p>
      </div>
      <p className="story-footer">GrainLedger <span>Traceability starts with trust.</span></p>
    </section>
    <section className="login-form">
      <LocalAuth oauthError={oauthError} connectionError={error} onAuthenticated={setUser} onRetry={() => void loadSession()} farmerInvitation={farmerInvitation} />
    </section>
  </main>;

  if (user.role === 'Farmer') return <FarmerWorkspace key={user.id} user={user} onLogout={() => void logout()} onReload={() => { setFarmerInvitation(null); void loadSession(); }} invitationToken={farmerInvitation?.token} />;

  const canReadFarmers = user.permissions.includes('farms.read') || user.permissions.includes('farms.write');
  const canManageFarmerAccess = user.permissions.includes('farmer-access.manage');
  const canWritePurchases = user.permissions.includes('purchases.write');
  const canReadPurchases = canWritePurchases || user.permissions.includes('lots.read.tenant');
  const canReadLedgerStock = ['lots.read.all', 'lots.read.facility', 'lots.read.tenant', 'purchases.write'].some(permission => user.permissions.includes(permission));
  const canReadSamples = canWritePurchases || user.permissions.includes('farms.read') || user.permissions.includes('lab.read') || user.permissions.includes('lab.write');
  const farmerPathId = path.match(/^\/capture\/farmers\/([^/]+)\/?$/)?.[1] ?? null;
  const selectedFarmerId = farmerPathId === 'new' || farmerPathId === 'access' ? null : farmerPathId;
  const selectedPlotId = path.match(/^\/capture\/plots\/([^/]+)\/?$/)?.[1] ?? null;
  const selectedPlotSeasonId = path.match(/^\/capture\/plot-seasons\/([^/]+)\/?$/)?.[1] ?? null;
  const selectedSprayId = path.match(/^\/capture\/spray-declarations\/([^/]+)\/?$/)?.[1] ?? null;
  const procurementPathId = path.match(/^\/capture\/procurements\/([^/]+)\/?$/)?.[1] ?? null;
  const selectedSourceLotId = path.match(/^\/capture\/source-lots\/([^/]+)\/?$/)?.[1] ?? null;
  const traceQuery = new URLSearchParams(path.split('?')[1] || '');
  const labTraceOrigin = path.startsWith('/ledger/trace?') && traceQuery.get('reportId') && traceQuery.get('resultId')
    ? { reportId: traceQuery.get('reportId')!, resultId: traceQuery.get('resultId')! } : undefined;
  const samplePathId = path.match(/^\/capture\/samples\/([^/]+)\/?$/)?.[1] ?? null;
  const adminSection: AdminSection = path.startsWith('/admin/mrl-lookup') ? 'mrl-lookup' : path.startsWith('/admin/mrl') ? 'mrl' : path.startsWith('/admin/catalogs') ? 'catalogs' : path.startsWith('/admin/crop-seasons') ? 'crop-seasons' : 'people';
  const canOpenLedger = ledgerSections.some(section => section.permissions.some(permission => user.permissions.includes(permission)));
  const canManageResiduePolicies = user.permissions.includes('platform.configure') && user.permissions.includes('residue.policy.manage');

  return <div className="workspace">
    <aside className="sidebar">
      <Brand />
      <p className="nav-caption">WORKSPACE</p>
      <nav aria-label="Main navigation">
        <button aria-current={tab === 'profile' ? 'page' : undefined} onClick={() => openTab('profile')}><span aria-hidden="true">◉</span> My profile</button>
        {canOpenLedger && <button aria-current={tab === 'ledger' ? 'page' : undefined} onClick={() => openTab('ledger')}><span aria-hidden="true">▤</span> Ledger</button>}
        {user.role === 'Administrator' && <button aria-current={tab === 'administration' ? 'page' : undefined} onClick={() => openTab('administration')}><span aria-hidden="true">▦</span> Administration</button>}
        {canManageResiduePolicies && <button aria-current={tab === 'admin-residue-policies' ? 'page' : undefined} onClick={() => openTab('admin-residue-policies')}><span aria-hidden="true">▧</span> Residue policy packs</button>}
        {canReadFarmers && <button aria-current={tab === 'farmers' ? 'page' : undefined} onClick={() => openTab('farmers')}><span aria-hidden="true">▤</span> Farmers</button>}
        {canReadFarmers && <button aria-current={tab === 'sprays' ? 'page' : undefined} onClick={() => openTab('sprays')}><span aria-hidden="true">◈</span> Spray declarations</button>}
        {canReadPurchases && <button aria-current={tab === 'procurements' ? 'page' : undefined} onClick={() => openTab('procurements')}><span aria-hidden="true">▣</span> Paddy intake</button>}
        {canReadSamples && <button aria-current={tab === 'samples' ? 'page' : undefined} onClick={() => openTab('samples')}><span aria-hidden="true">◇</span> Samples</button>}
        {exportReady && <button aria-current={tab === 'export' ? 'page' : undefined} onClick={() => openTab('export')}><span aria-hidden="true">▧</span> Export orders</button>}
        {(user.permissions.includes('lab.read') || user.permissions.includes('lab.write')) && <button aria-current={tab === 'lab' ? 'page' : undefined} onClick={() => openTab('lab')}><span aria-hidden="true">▤</span> Laboratory reports</button>}
        {user.role === 'CustomerManager' && user.permissions.includes('residue.company-policy.manage') && <button aria-current={tab === 'residue-policies' ? 'page' : undefined} onClick={() => openTab('residue-policies')}><span aria-hidden="true">▧</span> Residue profiles</button>}
        {user.role === 'CustomerManager' && user.permissions.includes('byproduct.variety-policy.manage') && <button aria-current={tab === 'byproduct-mixing' ? 'page' : undefined} onClick={() => openTab('byproduct-mixing')}><span aria-hidden="true">▧</span> Byproduct mixing</button>}
        {user.role === 'CustomerManager' && user.permissions.includes('blend.assessment-policy.manage') && user.permissions.includes('blend.quality-evidence.manage') && <button aria-current={tab === 'export-assessment' ? 'page' : undefined} onClick={() => openTab('export-assessment')}><span aria-hidden="true">▧</span> Export assessment</button>}
      </nav>
      <div className="sidebar-bottom"><span className="avatar">{user.displayName.slice(0, 1).toUpperCase()}</span><div><strong>{user.displayName}</strong><span>{roleLabel(user.role)}</span></div></div>
    </aside>
    <div className="workspace-body">
      <header className="topbar"><span>{user.organizationName || 'Personal account'} <span className="separator">/</span> {tab === 'profile' ? 'My profile' : tab === 'administration' ? 'Administration' : tab === 'ledger' ? 'Ledger' : tab === 'farmers' ? 'Farmers' : tab === 'sprays' ? 'Spray declarations' : tab === 'procurements' ? 'Paddy intake' : tab === 'mrl' ? 'Applicable MRL' : tab === 'lab' ? 'Laboratory reports' : tab === 'export' ? 'Export orders' : tab === 'residue-policies' ? 'Residue profiles' : tab === 'admin-residue-policies' ? 'Residue policy packs' : tab === 'export-assessment' ? 'Export assessment' : tab === 'byproduct-mixing' ? 'Byproduct mixing' : 'Samples'}</span><button className="text-button" disabled={signingOut} onClick={() => void logout()}>Sign out <span aria-hidden="true">↗</span></button></header>
      <main className="content">
        {error && <div className="notice error" role="alert">{error}</div>}
        {tab === 'export-assessment' && user.role === 'CustomerManager' && user.permissions.includes('blend.assessment-policy.manage') && user.permissions.includes('blend.quality-evidence.manage') ? <ExportAssessment companyId={user.organizationId || ''} />
          : tab === 'export' && user.permissions.includes('export-orders.read') ? (exportReady
            ? <ExportOrders key={`${user.id}:${user.role}:${user.organizationId}:${user.permissions.join(',')}`} userId={user.id} canExecuteContainers={user.role === 'ExportStaff' && user.permissions.includes('containers.write') && user.permissions.includes('residue.evaluate')} canHoldContainers={user.role === 'CustomerManager' && user.permissions.includes('holds.manage')} canWrite={user.permissions.includes('export-orders.write')} canApprove={user.role === 'CustomerManager' && user.permissions.includes('blend.approve')} canPropose={user.permissions.includes('blend.propose') && user.permissions.includes('residue.evaluate')} canReadLedger={user.permissions.includes('lots.read.tenant')} path={path} onNavigate={openExportPath} listState={exportListState} onListStateChange={setExportListState} />
            : <div className="notice">Export orders are not available until the database update is deployed.</div>)
          : tab === 'export' ? <div className="notice error" role="alert">Your account cannot view export orders or container details.</div>
          : tab === 'mrl' && user.permissions.includes('mrl.read') ? <MrlLookup />
          : tab === 'administration' && user.role === 'Administrator' ? <AdminWorkspace user={user} section={adminSection} onSelect={openAdminSection} />
          : tab === 'ledger' && canOpenLedger ? <LedgerWorkspace user={user} initialLabOrigin={labTraceOrigin} initialLotId={path.match(/^\/ledger\/lots\/([^/]+)$/)?.[1]} />
          : tab === 'admin-residue-policies' ? (canManageResiduePolicies ? <ResidueRuleMaintenance active allowed /> : <div className="notice error" role="alert">Your account cannot manage residue policy packs.</div>)
          : tab === 'residue-policies' && user.role === 'CustomerManager' && user.permissions.includes('residue.company-policy.manage') ? <CompanyResiduePolicies active allowed companyId={user.organizationId || ''} />
          : tab === 'byproduct-mixing' && user.role === 'CustomerManager' && user.permissions.includes('byproduct.variety-policy.manage') ? <ByproductVarietyPolicy />
          : tab === 'byproduct-mixing' ? <div className="notice error" role="alert">Your account cannot manage byproduct mixing.</div>
          : tab === 'lab' && (user.permissions.includes('lab.read') || user.permissions.includes('lab.write')) ? <LabReports canWrite={user.permissions.includes('lab.write')} canManageResidueEvidence={user.permissions.includes('residue.evidence.manage')} companyId={user.organizationId || ''} onTraceResult={user.permissions.includes('trace.read.tenant') ? origin => openCapturePath(`/ledger/trace?reportId=${encodeURIComponent(origin.reportId)}&resultId=${encodeURIComponent(origin.resultId)}`, 'ledger') : undefined} onOpenSample={id => openCapturePath(`/capture/samples/${id}`, 'samples')} onOpenSourceLot={canReadPurchases ? id => openCapturePath(`/capture/source-lots/${id}`, 'procurements') : undefined} />
          : tab === 'procurements' && selectedSourceLotId ? (canReadPurchases
            ? <SourceLotDetail id={selectedSourceLotId} canWriteSamples={canWritePurchases} canReadLab={user.permissions.includes('lab.read') || user.permissions.includes('lab.write')} userId={user.id} companyId={user.organizationId || ''} onBack={id => id ? openCapturePath(`/capture/procurements/${id}`, 'procurements') : openTab('procurements')} onOpenSample={id => openCapturePath(`/capture/samples/${id}`, 'samples')} onOpenSourceLot={id => openCapturePath(`/capture/source-lots/${id}`, 'procurements')} onOpenLedgerLot={canReadLedgerStock ? id => openCapturePath(`/ledger/lots/${encodeURIComponent(id)}`, 'ledger') : undefined} onOpenFarmer={canReadFarmers ? id => selectFarmer(id) : undefined} onOpenPlot={canReadFarmers ? selectPlot : undefined} onOpenPlotSeason={canReadFarmers ? selectPlotSeason : undefined} />
            : <div className="notice error" role="alert">Your account cannot view source lots.</div>)
          : tab === 'procurements' && procurementPathId === 'new' ? (canWritePurchases
            ? <ProcurementForm userId={user.id} companyId={user.organizationId || ''} onBack={() => openTab('procurements')} onCreated={id => openCapturePath(`/capture/procurements/${id}`, 'procurements')} />
            : <div className="notice error" role="alert">Your account cannot record procurement.</div>)
          : tab === 'procurements' && procurementPathId ? (canReadPurchases
            ? <ProcurementDetail user={user} id={procurementPathId} onBack={() => openTab('procurements')} onOpenSourceLot={id => openCapturePath(`/capture/source-lots/${id}`, 'procurements')} onOpenFarmer={canReadFarmers ? id => selectFarmer(id) : undefined} onOpenPlot={canReadFarmers ? selectPlot : undefined} onOpenPlotSeason={canReadFarmers ? selectPlotSeason : undefined} />
            : <div className="notice error" role="alert">Your account cannot view procurement.</div>)
          : tab === 'procurements' ? (canReadPurchases
            ? <Procurements canCreate={canWritePurchases} onCreate={() => openCapturePath('/capture/procurements/new', 'procurements')} onOpen={id => openCapturePath(`/capture/procurements/${id}`, 'procurements')} onOpenPlotSeason={id => openCapturePath(`/capture/plot-seasons/${id}`, 'farmers')} initialState={intakeListState} onStateChange={setIntakeListState} />
            : <div className="notice error" role="alert">Your account cannot view procurement.</div>)
          : tab === 'samples' && samplePathId ? (canReadSamples
            ? <SampleDetail id={samplePathId} userId={user.id} companyId={user.organizationId || ''} canHandover={canWritePurchases} canReadSourceLot={canReadPurchases} canReadLab={user.permissions.includes('lab.read') || user.permissions.includes('lab.write')} canWriteLab={user.permissions.includes('lab.write')} onBack={id => id && canReadPurchases ? openCapturePath(`/capture/source-lots/${id}`, 'procurements') : openTab('samples')} onOpenProcurement={id => openCapturePath(`/capture/procurements/${id}`, 'procurements')} onOpenFarmer={canReadFarmers ? id => selectFarmer(id) : undefined} onOpenPlot={canReadFarmers ? selectPlot : undefined} />
            : <div className="notice error" role="alert">Your account cannot view samples.</div>)
          : tab === 'samples' ? (canReadSamples
            ? <><div className="page-heading"><span className="eyebrow">SAMPLE CUSTODY</span><h1>Samples</h1><p className="muted">Reopen a sample to review or add handovers.</p></div><SampleList onOpen={id => openCapturePath(`/capture/samples/${id}`, 'samples')} /></>
            : <div className="notice error" role="alert">Your account cannot view samples.</div>)
          : tab === 'sprays' && selectedSprayId ? (canReadFarmers
            ? <SprayDetail id={selectedSprayId} backLabel="Back to declarations" onBack={plotSeasonId => window.history.state?.fromSprayList ? openTab('sprays') : plotSeasonId ? selectPlotSeason(plotSeasonId) : openTab('sprays')} />
            : <div className="notice error" role="alert">Your account cannot view spray declarations.</div>)
          : tab === 'sprays' ? (canReadFarmers
            ? <SprayDeclarations onOpen={selectSprayFromList} onOpenPlotSeason={selectPlotSeason} initialPage={sprayListPage} onPageChange={setSprayListPage} />
            : <div className="notice error" role="alert">Your account cannot view spray declarations.</div>)
          : tab === 'farmers' && selectedSprayId ? (canReadFarmers
            ? <SprayDetail id={selectedSprayId} onBack={plotSeasonId => plotSeasonId ? selectPlotSeason(plotSeasonId) : openTab('farmers')} />
            : <div className="notice error" role="alert">Your account does not have access to pesticide declarations.</div>)
          : tab === 'farmers' && selectedPlotSeasonId ? (canReadFarmers
            ? <PlotSeasonDetail id={selectedPlotSeasonId} onBack={plotId => plotId ? selectPlot(plotId) : openTab('farmers')} onOpenSpray={selectSpray} canCreate={user.permissions.includes('farms.write')} userId={user.id} companyId={user.organizationId || ''} />
            : <div className="notice error" role="alert">Your account does not have access to plot-season records.</div>)
          : tab === 'farmers' && selectedPlotId ? (canReadFarmers
            ? <PlotDetail id={selectedPlotId} onBack={selectFarmer} onOpenPlotSeason={selectPlotSeason} canCreate={user.permissions.includes('farms.write')} userId={user.id} companyId={user.organizationId || ''} />
            : <div className="notice error" role="alert">Your account does not have access to plot records.</div>)
          : tab === 'farmers' ? (canReadFarmers
            ? <Farmers key={`${user.id}:${user.organizationId}`} selectedId={selectedFarmerId} showCreateInitially={farmerPathId === 'new'} onSelect={selectFarmer} onOpenPlot={selectPlot} canCreate={user.permissions.includes('farms.write')} canManagePreharvestPolicy={user.role === 'CustomerManager'} accessUser={canManageFarmerAccess ? user : undefined} userId={user.id} companyId={user.organizationId || ''} />
            : <div className="notice error" role="alert">Your account does not have access to farmer records.</div>)
            : <Profile user={user} onUpdate={setUser} onReload={() => void loadSession()} onInvitationAccepted={() => { setFarmerInvitation(null); void loadSession(); }} invitationToken={farmerInvitation?.token} onLogoutAll={() => void logout(true)} signingOut={signingOut} />}
      </main>
    </div>
  </div>;
}

function Brand() { return <div className="brand"><span className="brand-icon" aria-hidden="true">❧</span> GrainLedger<span className="brand-dot">.</span></div>; }

function Profile({ user, onUpdate, onReload, onInvitationAccepted, invitationToken, onLogoutAll, signingOut }: { user: User; onUpdate: (user: User) => void; onReload: () => void; onInvitationAccepted: () => void; invitationToken?: string; onLogoutAll: () => void; signingOut: boolean }) {
  const [name, setName] = useState(user.displayName);
  const [phone, setPhone] = useState(user.phoneNumber || '');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [saved, setSaved] = useState(false);

  async function save(event: FormEvent) {
    event.preventDefault();
    setBusy(true); setError(''); setSaved(false);
    try {
      const updated = await api<User>('/api/profile', { method: 'PUT', body: JSON.stringify({ displayName: name.trim(), phoneNumber: phone.trim() || null }) });
      onUpdate(updated); setName(updated.displayName); setPhone(updated.phoneNumber || ''); setSaved(true);
    } catch (e) { setError(errorMessage(e)); }
    finally { setBusy(false); }
  }

  return <>
    <div className="page-heading"><span className="eyebrow">ACCOUNT SETTINGS</span><h1>My profile</h1><p className="muted">Manage your personal details and review your workspace access.</p></div>
    {!user.role && <div className="notice pending"><strong>Your account is ready. Workspace access is next.</strong><p>Ask your administrator to assign your organization and role. You can update your profile while you wait.</p><button className="text-button" onClick={onReload}>Refresh access</button></div>}
    {!user.role && <FarmerInvitationAccept userId={user.id} onAccepted={onInvitationAccepted} initialToken={invitationToken} />}
    <div className="profile-grid">
      <section className="panel"><div className="panel-heading"><h2>Personal details</h2><p className="muted">How your team sees you in GrainLedger.</p></div>
        <form onSubmit={save}>
          <div className="identity-preview"><span className="avatar large">{user.displayName.slice(0, 1).toUpperCase()}</span><div><strong>{user.displayName}</strong><span className="muted">GrainLedger account</span></div></div>
          <label>Full name<input autoComplete="name" value={name} onChange={e => { setName(e.target.value); setSaved(false); }} required maxLength={100} disabled={busy} /></label>
          <label>Email address<input type="email" value={user.email} readOnly aria-describedby="email-help" /></label>
          <p className="field-help" id="email-help">This is the verified address for this GrainLedger account.</p>
          <label>Phone number <span className="optional">(optional)</span><input type="tel" autoComplete="tel" placeholder="+84 …" value={phone} onChange={e => { setPhone(e.target.value); setSaved(false); }} maxLength={30} disabled={busy} /></label>
          {error && <div className="notice error" role="alert">{error}</div>}
          <div className="form-footer"><span role="status" className="success">{saved ? 'Changes saved.' : ''}</span><button type="submit" disabled={busy || !name.trim()}>{busy ? 'Saving…' : 'Save changes'}</button></div>
        </form>
      </section>
      <div className="stack">
        <section className="panel"><div className="panel-heading"><h2>Workspace access</h2><p className="muted">Assigned by your administrator.</p></div><dl><dt>Organization</dt><dd>{user.organizationName || 'Not assigned'}</dd><dt>Role</dt><dd><span className="badge">{roleLabel(user.role)}</span></dd><dt>Account status</dt><dd><span className="status-dot" /> {user.role ? 'Active' : 'Pending assignment'}</dd></dl>
          {user.permissions.length > 0 && <details><summary>Your permissions ({user.permissions.length})</summary><ul className="permissions">{user.permissions.map(p => <li key={p}>{p}</li>)}</ul></details>}
        </section>
        <section className="panel security"><h2>Sign-in & security</h2><p className="muted">Your session is protected by a secure browser cookie. Use the button below if you no longer trust another signed-in device.</p><button className="secondary" disabled={signingOut} onClick={onLogoutAll}>{signingOut ? 'Signing out…' : 'Sign out on all devices'}</button></section>
      </div>
    </div>
  </>;
}
