import { AccessSettings } from './access-settings';
import { ReadSample } from './read-sample';
import { AgentEditor } from './agent-editor';
import { OllamaSettings } from './ollama-settings';
import { ScheduleApproval } from './schedule-approval';
import { Schedules } from './schedules';
import { DraftReview } from './draft-review';
import { Markdown } from './markdown';
import { ReviewPanel } from './review';
import { afterNextRender, Component, ElementRef, HostListener, inject, Injector, signal, viewChild } from '@angular/core';
import { DatePipe } from '@angular/common';
import { HttpClient, HttpErrorResponse, provideHttpClient, withXsrfConfiguration } from '@angular/common/http';
import { bootstrapApplication } from '@angular/platform-browser';
import { firstValueFrom } from 'rxjs';

interface AgentDetails {
  display?: string; agent: string; kind: string; modelIds: string[]; fixedModel: string | null;
  workspace: string | null; skills: {id: string; label: string; scope: string}[]; direct: string; deferred: string; guidance: string;
}
interface ModelOption {
  workspace?: {allowLocal:boolean; preferred:string|null; google:{id:string; label:string; model:string}[]};
  choices?: {id:string; label:string; model:string}[];readSample?: boolean;revision?: string; id: string; provider: string; model: string; label: string; configured: boolean}
interface Thread { readSample?: boolean; destination?: string; reader?: boolean; display?: string; plannerRecovery?: string | null; archived?: boolean; model: ModelOption | null; kind: "chat" | "handoff" | "linked" | "detached"; id: string; agentId: string; title: string; updated: string; status: string | null }
interface Message { role: 'user' | 'assistant'; stopReason?: string; content: {type: string; text: string}[] }
type Mutation = 'prompt' | 'steer' | 'follow_up' | 'abort' | 'clear_queue' | 'drain' | 'recover';
interface Checklist { version: number; items: {id: string; title: string; status: 'pending' | 'in_progress' | 'completed'}[] }
interface Queue {
  canClarify?: boolean;
  plannerReceipt?: string | null;
  workspaceReceipts?: string[] | null;
  workspaceOutcomes?: string[] | null;
  checklist?: Checklist | null;
  directoryUsage?: {receipts: number; reported: number; complete: boolean; input: number; output: number; cached: number | null} | null;
  steering: string[]; followUp: string[]; snapshot?: string;
  runId?: string | null; status?: string | null; needsRecovery?: boolean; completionLimited?: boolean; toolAdvice?: string | null;
}
type Event =
  | ({ type: 'queue_update' } & Queue)
  | { type: 'response'; id: string; command: string; success: boolean;
      data?: { messages?: Message[]; isStreaming?: boolean; pendingMessageCount?: number } }
  | { type: 'agent_start' | 'agent_settled' | 'tool_execution_end' }
  | { type: 'message_end'; message: Message }
  | { type: 'message_update'; assistantMessageEvent: { type: string; delta?: string } };

@Component({
  selector: 'af-chat',
  imports: [AccessSettings, ReadSample, AgentEditor, OllamaSettings, ScheduleApproval, Schedules, DatePipe, ReviewPanel, Markdown, DraftReview],
  templateUrl: './chat.html'
})
class Chat {
  private http = inject(HttpClient);
  private injector = inject(Injector);
  private socket?: WebSocket;
  private generation = 0;
  private transcript = viewChild<ElementRef<HTMLElement>>('transcript');
  private lastTop = 0;
  readingEarlier = signal(false);
  pending = signal<Mutation | null>(null);
  uncertain = signal(false);
  queue = signal<Queue>({steering: [], followUp: []});
  verifying = signal(true);
  private queueRead = 0;
  private acknowledgement?: number;
  private requestId?: string;
  catchingUp = signal(false);
  autoQuestion = signal(true);
  autoResult = signal(true);
  keepOpen = signal(false);
  private drafts = new Map<string, {text: string; autoQuestion: boolean; autoResult: boolean; keepOpen: boolean}>();
  private unresolved = new Set<string>();

  // No draft text in browser storage. Only a warning survives a tab reload.
  private marker() { return 'fletch-check-' + this.active()!.id; }

  mark(value: boolean) {
    const key = this.marker();
    if (value) this.unresolved.add(key);
    else this.unresolved.delete(key);
    try {
      if (value) sessionStorage.setItem(key, '1');
      else sessionStorage.removeItem(key);
    } catch { /* In-memory warning still works if storage is disabled. */ }
  }

  checked() {
    this.mark(false);
    this.uncertain.set(false);
  }

  private remember() {
    const id = this.active()?.id;
    if (!id) return;
    const draft = {text: this.draft(), autoQuestion: this.autoQuestion(), autoResult: this.autoResult(), keepOpen: this.keepOpen()};
    if (draft.text || !draft.autoQuestion || !draft.autoResult || draft.keepOpen) this.drafts.set(id, draft);
    else this.drafts.delete(id);
  }

  private async readQueue() {
    this.verifying.set(true);
    const ticket = ++this.queueRead;
    const id = this.active()!.id;
    try {
      const queue = await firstValueFrom(this.http.get<Queue>('/api/threads/' + id + '/queue', {timeout: 10000}));
      if (ticket === this.queueRead) {
        // The checklist can arrive after the transcript on reopen. Keep the
        // latest reply in view once the panel has taken its share of the height.
        if (queue.checklist?.version && queue.checklist.version !== this.queue().checklist?.version) {
          afterNextRender(() => {
            if (ticket === this.queueRead) this.scrollToLatest();
          }, {injector: this.injector});
        }
        this.queue.set(queue);
        if (queue.needsRecovery) {
          this.state.set('Recovery');
          this.catchingUp.set(false);
        } else if (this.state() === 'Recovery' ||
                   (queue.status === 'Interrupted' && (this.catchingUp() || this.state() === 'Working'))) {
          // Recovery has no Pi settlement event. Another tab may have finished
          // between get_state and this read, even if its notification was lost.
          this.sync();
          return;
        } else if (this.catchingUp() && this.state() === 'Connecting') {
          this.state.set('Working');
        }
        this.verifying.set(false);
      }
    } catch (e) {
      if (ticket === this.queueRead) {
        if (e instanceof HttpErrorResponse && e.status === 401) return this.accessEnded();
        if (e instanceof HttpErrorResponse && e.status === 404) return this.unavailable(id);
        this.error.set('Could not verify the queue. Reconnect to check pending work.');
        this.socket?.close();
      }
    }
  }

  session = signal<'loading' | 'locked' | 'open'>('loading');
  files = signal<string[]>([]);
  managing = signal(false);
  private agentScreen = viewChild(AgentEditor);
  private returnPath?: string;

  openAgents() {
    this.returnPath = location.pathname;
    history.pushState(null, '', '/agents');
    this.managing.set(true);
  }

  closeAgents() {
    if (location.pathname !== '/agents' || !this.returnPath) {
      this.managing.set(false);
      if (location.pathname === '/agents') history.replaceState(null, '', '/');
    } else history.back();
  }
  private catalogRead = 0;
  async refreshAgents(announce = false) {
    if (this.session() !== 'open') return;
    if (announce) this.sessions.postMessage('agents-changed');
    const ticket = ++this.catalogRead;
    try {
      const agents = await firstValueFrom(this.http.get<AgentDetails[]>('/api/agents/details', {timeout: 10000}));
      if (ticket !== this.catalogRead) return;
      this.agents.set(agents);
    } catch (e) {
      if (ticket !== this.catalogRead) return;
      if (e instanceof HttpErrorResponse && e.status === 401) return this.accessEnded();
      this.error.set('Could not refresh agents. Reload before starting another chat.');
    }
  }
  agents = signal<AgentDetails[]>([]);
  agentLabel() { return this.active()?.display ?? this.details()?.display ?? (this.active() || this.details() ? this.agent() : "a current agent"); }
  details() { return this.agents().find(item => item.agent === this.agent()); }
  availability() {
    if (this.details()?.fixedModel) return this.details()?.fixedModel;
    if (this.providerStale()) return 'Settings changed · Reload';
    if (!this.configured()) return this.sessionModel() ? 'Session setup required' : 'Model unavailable';
    const selected = this.target();
    const status = this.sessionModel() ? 'Session configured' : 'Host configured';
    return selected ? status + ' · ' + selected.provider + ' · ' + selected.label : status + ' · Choose model';
  }
  agent = signal('');
  models = signal<ModelOption[]>([]);
  loopback() { return this.sessionModel()?.id.startsWith('v1/loopback-ollama/') === true; }
  sessionModel() { return this.models().find(m => m.revision); }
  providerStale = signal(false);
  providerChanged() {
    this.sessions.postMessage('ollama-changed');
    location.reload();
  }
  modelId = signal('');
  completed(list: Checklist) { return list.items.filter(item => item.status === 'completed').length; }
  cloudPlanner() { return this.agent() === 'Schedule planner · Ollama GPT-OSS 120B'; }
  planning() { return this.cloudPlanner() || this.agent() === 'Schedule planner · local'; }
  editing() { return this.details()?.kind === 'editor' || (!!this.active()?.archived && this.agent().startsWith("Workspace Editor · ")); }
  workspace() { return this.details()?.kind === 'workspace' || (this.active()?.model?.configured === false && this.agent().startsWith('Workspace · ')); }
  hasSkill(id: string) { return this.workspace() && this.details()?.skills.some(s => s.id === id); }
  personal() { return this.workspace() || this.agent() === 'Personal assistant'; }
  cloudList() { return this.personal() || this.agent() === 'Cloud checklist'; }
  sessionAgent() { return !!this.active()?.destination || this.details()?.kind === 'session'; }
  remote() { return !!this.active()?.model || !!this.details()?.modelIds.length; }
  choices() { return this.models().filter(m => this.details()?.modelIds.includes(m.id)); }
  configured() { return this.choices().some(m => m.configured); }
  target() { return this.active()?.model ?? this.choices().find(m => m.id === this.modelId()); }
  choose(agent: string) {
    this.agent.set(agent);
    this.modelId.set((this.personal() || !!this.sessionModel()?.workspace) && this.configured() ? this.choices()[0].id : '');
    this.error.set('');
  }
  threads = signal<Thread[]>([]);
  active = signal<Thread | undefined>(undefined);
  messages = signal<Message[]>([]);
  partial = signal('');
  draft = signal('');
  private composer = viewChild<ElementRef<HTMLTextAreaElement>>('composer');

  insertReaderCommand(command: 'read README.md' | 'skill') {
    if (this.draft()) return;
    this.draft.set(command);
    afterNextRender(() => this.composer()?.nativeElement.focus(), {injector: this.injector});
  }

  drawer = signal(false);
  hasSchedules = signal(false);
  settingsPage = signal('');
  settingsOpen() { return !!this.settingsPage(); }
  settingsTabs() {
    const tabs = ['Workspaces', 'Skills', 'System'];
    return this.sessionModel()?.workspace ? ['Providers', ...tabs] : tabs;
  }
  expires = signal('');
  skipSetup = signal(false);
  private settingsDraft?: {agent:string; model:string; revision?:string; text:string;
    autoQuestion:boolean; autoResult:boolean; keepOpen:boolean};
  private rememberNewDraft() {
    if (!this.settingsOpen() && !this.active() && !this.schedulePath() && this.draft()) {
      this.settingsDraft = {agent:this.agent(), model:this.modelId(), revision:this.sessionModel()?.revision,
        text:this.draft(), autoQuestion:this.autoQuestion(), autoResult:this.autoResult(), keepOpen:this.keepOpen()};
    }
  }
  settings(navigate = true, page = this.settingsTabs()[0].toLowerCase()) {
    if (page === this.settingsPage()) return;
    this.rememberNewDraft();
    this.remember();
    this.clear();
    this.settingsPage.set(page);
    if (page === 'skills' || page === 'workspaces') void this.refreshAgents();
    if (navigate) history.pushState(null, '', '/settings/' + page);
  }
  prepareTest() {
    if (this.providerStale() || !this.sessionModel()?.configured) return;
    if (this.settingsDraft && !confirm('Discard the unsent new chat draft and prepare a separate test message?')) return;
    this.settingsDraft = undefined;
    this.select();
    this.choose('Assistant');
    this.draft.set('Reply with a short greeting.');
  }
  schedulePath = signal('');
  state = signal<'Connecting' | 'Ready' | 'Working' | 'Disconnected' | 'Paused' | 'Recovery' | 'Read only'>('Connecting');
  error = signal('');

  signOutState = signal<'idle' | 'pending' | 'unconfirmed'>('idle');
  private sessionGeneration = 0;
  private sessionTimer?: number;
  private sessions = new BroadcastChannel('owner');

  constructor() {
    this.sessions.onmessage = event => {
      if (event.data === 'agents-changed') void this.refreshAgents();
      if (event.data === 'ollama-changed' && this.sessionModel()) { this.providerStale.set(true); void this.refreshAgents(); }
      if (event.data === 'logout') this.lock();
      else if (this.active() && event.data?.recovered === this.active()?.id &&
               this.socket?.readyState === WebSocket.OPEN) this.sync();
    };
    void this.start();
  }

  @HostListener('window:focus')
  recheck() {
    if (!this.active() || this.socket?.readyState !== WebSocket.OPEN) return;
    if (this.state() === 'Recovery') this.sync();
    else if (!this.verifying()) void this.readQueue();
  }

  unavailable(id: string) {
    this.drafts.delete(id);
    this.threads.update(list => list.filter(t => t.id !== id));
    this.clear();
    this.draft.set('');
    this.choose(this.agents()[0].agent);
    this.state.set('Ready');
    history.replaceState(null, '', '/');
    this.error.set('Access to this conversation is unavailable. Start a new chat.');
  }

  private clear() {
    clearTimeout(this.acknowledgement);
    this.catchingUp.set(false);
    this.generation++;
    this.lastTop = 0;
    this.readingEarlier.set(false);
    this.socket?.close();
    this.socket = undefined;
    this.messages.set([]);
    this.resetPartial();
    this.error.set('');
    this.pending.set(null);
    this.uncertain.set(false);
    this.queueRead++;
    this.queue.set({steering: [], followUp: []});
    this.active.set(undefined);
    this.autoQuestion.set(true);
    this.autoResult.set(true);
    this.keepOpen.set(false);
    this.drawer.set(false);
    this.settingsPage.set('');
    this.schedulePath.set('');
    this.state.set('Connecting');
  }

  lock() {
    this.signOutState.set('idle');
    window.clearTimeout(this.sessionTimer);
    this.clear();
    this.returnPath = undefined;
    this.drafts.clear();
    this.settingsDraft = undefined;
    this.threads.set([]);
    this.catalogRead++;
    this.managing.set(false);
    this.agents.set([]);
    this.agent.set('');
    this.modelId.set('');
    this.models.set([]);
    this.files.set([]);
    this.draft.set('');
    this.session.set('locked');
  }

  private async start() {
    const gen = this.generation;
    try {
      const info = await firstValueFrom(this.http.get<{authenticated: boolean; schedules: boolean; remainingMs: number}>('/api/session'));
      if (gen !== this.generation) return;
      if (!info.authenticated) return this.lock();
      this.hasSchedules.set(info.schedules);
      window.clearTimeout(this.sessionTimer);
      this.expires.set(new Date(Date.now() + info.remainingMs).toLocaleString());
      this.sessionTimer = window.setTimeout(() => this.lock(), info.remainingMs + 1);
      const agents = await firstValueFrom(this.http.get<AgentDetails[]>('/api/agents/details'));
      if (gen !== this.generation) return;
      const models = await firstValueFrom(this.http.get<ModelOption[]>('/api/models'));
      if (gen !== this.generation) return;
      const files = agents.some(a => a.kind === 'editor')
        ? await firstValueFrom(this.http.get<string[]>('/api/editor/files')) : [];
      if (gen !== this.generation) return;
      this.files.set(files);
      this.models.set(models);
      this.providerStale.set(false);
      this.agents.set(agents);
      if (this.session() !== 'open') this.sessionGeneration++;
      this.session.set('open');
      await this.refresh(gen);
      if (gen === this.generation) this.route();
    } catch { if (gen === this.generation) { this.lock(); this.error.set('Cannot load the workspace. Refresh to reconnect.'); } }
  }

  async pair(code: string) {
    this.session.set('loading');
    try {
      await firstValueFrom(this.http.get('/api/session'));
      await firstValueFrom(this.http.post('/api/session', {code: code.trim()}));
      await this.start();
    } catch { this.lock(); this.error.set('Pairing failed. Check the current code and refresh.'); }
  }

  // A 401 (including the refresh after socket closure) can confirm loss of
  // access even when the initiating DELETE response never arrives.
  accessEnded() {
    const signingOut = this.signOutState() !== 'idle';
    this.lock();
    if (signingOut) this.sessions.postMessage('logout');
  }

  async logout() {
    if (this.session() !== 'open' || this.signOutState() === 'pending') return;
    const session = this.sessionGeneration;
    this.signOutState.set('pending');
    try {
      const response = await firstValueFrom(this.http.delete('/api/session', {observe: 'response', timeout: 10000}));
      if (session !== this.sessionGeneration || this.session() !== 'open') return;
      if (response.status === 204) this.accessEnded();
      else this.signOutState.set('unconfirmed');
    } catch (error) {
      if (session !== this.sessionGeneration || this.session() !== 'open') return;
      if (error instanceof HttpErrorResponse && error.status === 401) this.accessEnded();
      else this.signOutState.set('unconfirmed');
    }
  }

  async openSample(id: string) {
    const fromAgents = this.managing();
    const gen = this.generation;
    try {
      await this.refresh(gen);
      if (gen !== this.generation || fromAgents !== this.managing() ||
          (fromAgents && location.pathname !== '/agents')) return;
      const thread = this.threads().find(t => t.id === id && t.readSample && t.archived);
      if (thread) {
        this.rememberNewDraft();
        if (fromAgents) {
          this.returnPath = undefined;
          this.managing.set(false);
          history.replaceState(null, '', '/t/' + thread.id);
        }
        this.select(thread, !fromAgents);
        return;
      }
    } catch { if (gen !== this.generation) return; }
    this.error.set('Refresh to check saved history. Do not resubmit the request.');
  }

  private async refresh(gen: number) {
    const list = await firstValueFrom(this.http.get<Thread[]>('/api/threads'));
    if (gen !== this.generation) return;
    this.threads.set(list);
    if (this.active()) {
      const current = list.find(t => t.id === this.active()?.id);
      if (!current) return this.unavailable(this.active()!.id);
      this.active.set(current);
    }
  }

  toggleDrawer(target: HTMLButtonElement) {
    this.drawer.update(open => !open);
    // Wait until the destination is visible and no longer inert.
    afterNextRender(() => target.focus(), {injector: this.injector});
  }

  @HostListener('window:resize')
  resize() {
    if (window.innerWidth > 760) this.drawer.set(false);
  }

  @HostListener('window:popstate')
  route() {
    if (this.session() !== 'open') return;
    if (this.hasSchedules() && location.pathname === '/agents') {
      if (!this.agent() && !this.settingsOpen() && !this.schedulePath()) {
        this.select(undefined, false);
        this.returnPath = undefined;
      }
      this.managing.set(true);
      return;
    }
    if (this.managing()) {
      const screen = this.agentScreen();
      if (screen?.preventLeave()) {
        history.pushState(null, '', '/agents');
        return;
      }
      this.managing.set(false);
      if (location.pathname === this.returnPath) return;
    }
    const tab = this.settingsTabs().find(t => location.pathname === '/settings/' + t.toLowerCase());
    if (this.hasSchedules() && tab) return this.settings(false, tab.toLowerCase());
    if (this.hasSchedules() && location.pathname.split('/')[1] === 'schedules')
      return this.schedules(location.pathname, false);
    const id = location.pathname.split('/')[2];
    const thread = this.threads().find(t => t.id === id);
    this.select(thread, false);
    if (id && !thread) this.error.set('This conversation is unavailable. Start a new chat.');
  }

  schedules(path = '/schedules', navigate = true) {
    this.remember();
    this.clear();
    this.schedulePath.set(path);
    if (navigate) history.pushState(null, '', path);
  }

  select(thread?: Thread, navigate = true) {
    this.remember();
    this.clear();
    const unsent = thread ? undefined : this.settingsDraft;
    const saved = thread ? this.drafts.get(thread.id) : unsent;
    this.draft.set(saved?.text ?? '');
    if (saved) {
      this.autoQuestion.set(saved.autoQuestion);
      this.autoResult.set(saved.autoResult);
      this.keepOpen.set(saved.keepOpen);
    }
    this.choose(thread?.agentId ?? (unsent ? unsent.agent : this.agents()[0].agent));
    if (unsent) {
      this.settingsDraft = undefined;
      // Never substitute the current default for an unsent draft's original destination.
      this.modelId.set(!this.providerStale() && unsent.revision === this.sessionModel()?.revision ? unsent.model : '');
    }
    if (navigate) history.pushState(null, '', thread ? '/t/' + thread.id : '/');
    if (thread) this.connect(thread);
    else this.state.set('Ready');
  }

  projectReview() { return this.details()?.kind === 'review'; }
  panel() { return this.projectReview() || this.details()?.kind === 'local-link' || this.details()?.kind === 'panel'; }

  async send() {
    if (!this.active() && !this.details()) return;
    if (this.sessionAgent() && this.providerStale()) return;
    if (this.remote() && (this.providerStale() || !this.target()?.configured)) return;
    const message = this.draft().trim();
    if ((!message && !this.panel()) || message.length > (this.planning() ? 1024 : 4000) || this.pending() || this.uncertain() || this.state() !== 'Ready') return;
    this.error.set('');
    const gen = this.generation;
    if (!this.active()) {
      this.state.set('Connecting');
      try {
        const thread = await firstValueFrom(this.http.post<Thread>('/api/threads', { agentId: this.agent(), modelId: this.remote() ? this.target()?.id : undefined, providerRevision: this.remote() ? this.target()?.revision : undefined }));
        if (gen !== this.generation) return;
        history.pushState(null, '', '/t/' + thread.id);
        this.threads.update(list => [thread, ...list]);
        this.connect(thread, message);
      } catch (e) {
        if (gen !== this.generation) return;
        if (e instanceof HttpErrorResponse && e.status === 401) return this.accessEnded();
        this.state.set('Ready');
        this.error.set(e instanceof HttpErrorResponse && [400,409].includes(e.status)
          ? 'Selection unavailable. Refresh to check configured models.'
          : 'Could not confirm creation. Refresh before trying again.');
      }
    } else this.act('prompt');
  }

  private command(type: string, message?: string) {
    if (this.socket?.readyState !== WebSocket.OPEN) return this.socket?.close();
    const id = crypto.randomUUID();
    if (type === this.pending()) {
      this.requestId = id;
      const socket = this.socket;
      this.acknowledgement = window.setTimeout(() => {
        if (socket !== this.socket || id !== this.requestId || !this.pending()) return;
        this.uncertain.set(true);
        this.error.set('No acknowledgement received. Reconnect to check saved work.');
        socket.close();
      }, 12000);
    }
    this.socket.send(JSON.stringify({ id, type, message }));
  }

  act(type: Exclude<Mutation, 'drain' | 'recover'>) {
    if (this.pending() || this.uncertain() || this.socket?.readyState !== WebSocket.OPEN) return;
    const text = type === 'prompt' || type === 'steer' || type === 'follow_up';
    if (text && (!this.draft().trim() || this.draft().length > 4000)) return;
    this.error.set('');
    if (type === 'prompt') this.state.set('Connecting');
    this.pending.set(type);
    this.mark(true);
    this.command(type, text ? this.draft().trim() : undefined);
  }

  async settlePlanner() {
    const thread = this.active();
    if (!thread?.archived || !thread.plannerRecovery || this.state() !== 'Read only' || this.pending()) return;
    const gen = this.generation;
    this.pending.set('recover');
    this.error.set('');
    try {
      await firstValueFrom(this.http.post('/api/threads/' + thread.id + '/recover',
        {snapshot: thread.plannerRecovery}, {timeout: 12000}));
      if (gen === this.generation) await this.refresh(gen);
    } catch (e) {
      if (gen !== this.generation) return;
      if (e instanceof HttpErrorResponse && e.status === 401) return this.accessEnded();
      this.error.set('Recovery unconfirmed. Reload and inspect Schedules before acting.');
    } finally {
      if (gen === this.generation) this.pending.set(null);
    }
  }

  async reconcile(action: 'drain' | 'recover') {
    const snapshot = this.queue().snapshot;
    const id = this.active()?.id;
    const required = action === 'recover' ? 'Recovery' : 'Paused';
    if (!id || !snapshot || this.state() !== required || this.pending() || this.verifying() || this.uncertain()) return;
    const gen = this.generation;
    this.pending.set(action);
    this.mark(true);
    this.error.set('');
    try {
      await firstValueFrom(this.http.post('/api/threads/' + id + '/' + action, {snapshot}, {timeout: 12000}));
      if (action === 'recover') this.sessions.postMessage({recovered: id});
      if (gen === this.generation) this.checked();
    } catch (e) {
      if (gen !== this.generation) return;
      if (e instanceof HttpErrorResponse && e.status === 401) return this.accessEnded();
      if (e instanceof HttpErrorResponse && e.status === 404) return this.unavailable(id);
      if (e instanceof HttpErrorResponse && e.status === 409) {
        this.checked();
        this.error.set('The run or queue changed, or another process still owns it. Check the latest state.');
      } else this.uncertain.set(true);
    } finally {
      if (gen === this.generation) {
        this.pending.set(null);
        if (this.socket?.readyState === WebSocket.OPEN) {
          if (action === 'recover') this.sync();
          else {
            this.verifying.set(true);
            this.command('get_state');
          }
        }
      }
    }
  }

  reconnect() {
    const thread = this.active();
    this.clear();
    if (thread) this.connect(thread);
    else void this.start();
  }

  // The local owner-approved writer settles outside the chat socket. Read only,
  // without entering Connecting (which would dismiss the review dialog).
  refreshDraft(id: string) {
    if (id !== this.active()?.id || this.state() !== 'Ready' || this.pending() || this.uncertain() ||
        this.socket?.readyState !== WebSocket.OPEN) return;
    this.command('get_messages');
    void this.readQueue();
  }

  private sync() {
    this.queueRead++;
    this.verifying.set(true);
    this.state.set('Connecting');
    this.command('get_messages');
    this.command('get_state');
  }

  private async history(thread: Thread, gen: number) {
    try {
      const messages = await firstValueFrom(this.http.get<Message[]>('/api/threads/' + thread.id + '/history', {timeout: 10000}));
      if (gen !== this.generation) return;
      this.messages.set(messages);
      this.state.set('Read only');
      afterNextRender(() => {
        if (gen === this.generation && !this.readingEarlier()) this.scrollToLatest();
      }, {injector: this.injector});
    } catch (e) {
      if (gen !== this.generation) return;
      if (e instanceof HttpErrorResponse && e.status === 401) return this.accessEnded();
      this.unavailable(thread.id);
    }
  }

  private connect(thread: Thread, initial?: string) {
    this.verifying.set(true);
    this.active.set(thread);
    this.uncertain.set(this.unresolved.has(this.marker()));
    try { if (sessionStorage.getItem(this.marker())) this.uncertain.set(true); } catch {}
    if (thread.kind !== 'chat') {
      this.state.set('Ready');
      return;
    }
    this.state.set('Connecting');
    if (thread.archived || thread.model && !thread.model.configured) {
      void this.history(thread, this.generation);
      return;
    }
    const socket = this.socket = new WebSocket('wss://' + location.host + '/ws/' + thread.id);
    const gen = this.generation;
    let attaching = true;
    socket.onopen = () => { if (gen === this.generation) this.sync(); };
    socket.onclose = async () => {
      if (gen !== this.generation) return;
      clearTimeout(this.acknowledgement);
      if (this.pending()) this.uncertain.set(true);
      this.pending.set(null);
      this.queueRead++;
      this.state.set('Disconnected');
      this.resetPartial();
      if (!this.error()) this.error.set('Connection lost. Check saved messages before sending again.');
      try {
        await this.refresh(gen);
        const current = this.active();
        if (gen === this.generation && current?.display && current.archived) {
          this.error.set('');
          await this.history(current, gen);
        }
      }
      catch (e) { if (gen === this.generation && e instanceof HttpErrorResponse && e.status === 401) this.accessEnded(); }
    };
    socket.onmessage = frame => {
      if (gen !== this.generation || socket.readyState !== WebSocket.OPEN) return;
      const event: Event = JSON.parse(frame.data);
      if (event.type === 'response') {
        if (event.command === this.pending()) {
          if (event.id !== this.requestId) return;
          clearTimeout(this.acknowledgement);
          this.pending.set(null);
          this.checked();
          if (event.success) {
            if (['prompt','steer','follow_up'].includes(event.command)) this.draft.set('');
            if (event.command === 'prompt') this.state.set('Working');
          } else {
            this.error.set('Request declined. Check the thread before sending.');
            this.command('get_state');
          }
        } else if (!event.success) {
          this.error.set('Cannot load this conversation. Its history may exceed the stream limit.');
          socket.close();
        } else if (event.command === 'get_messages') {
          this.messages.set(event.data!.messages!);
          this.resetPartial();
        } else if (event.command === 'get_state') {
          if (!event.data!.isStreaming) this.catchingUp.set(false);
          else if (attaching) this.catchingUp.set(true);
          this.state.set(event.data!.isStreaming ? (this.catchingUp() ? 'Connecting' : 'Working')
            : event.data!.pendingMessageCount ? 'Paused' : 'Ready');
          attaching = false;
          void this.readQueue();
          if (initial && this.state() === 'Ready') this.act('prompt');
          initial = undefined;
        }
      } else if (event.type === 'agent_start') {
        this.state.set('Working');
        this.queueRead++;
        if (this.verifying()) void this.readQueue();
      } else if (event.type === 'tool_execution_end') {
        if (this.workspace()) void this.readQueue();
      } else if (event.type === 'queue_update') {
        this.queueRead++;
        // Pi queue events carry only pending inputs. Keep confirmed tool data
        // while invalidating the old queue snapshot and run status.
        const {checklist, directoryUsage, workspaceReceipts, workspaceOutcomes} = this.queue();
        this.queue.set({steering: event.steering, followUp: event.followUp, checklist, directoryUsage, workspaceReceipts, workspaceOutcomes});
        if (this.state() === 'Paused' || this.verifying()) this.command('get_state');
      } else if ((attaching || this.catchingUp()) && event.type !== 'agent_settled') {
        // A late reader lacks the beginning of the stream. Wait for committed history.
        return;
      } else if (event.type === 'message_end') {
        this.resetPartial();
        if (event.message.role === 'user' || event.message.stopReason === 'stop')
          this.messages.update(list => [...list, event.message]);
      } else if (event.type === 'message_update' && event.assistantMessageEvent.type === 'text_delta') {
        this.pendingText += event.assistantMessageEvent.delta;
        this.flushTimer ??= window.setTimeout(() => {
          this.flushTimer = undefined;
          this.partial.update(text => text + this.pendingText);
          this.pendingText = '';
          requestAnimationFrame(() => { if (gen === this.generation) this.scrollToLatest(); });
        }, 75);
        return;
      } else if (event.type === 'agent_settled') {
        this.catchingUp.set(false);
        this.sync();
        void this.refresh(gen).catch(() => {
          if (gen === this.generation) this.error.set('Thread list out of date. Refresh to check.');
        });
      }
      requestAnimationFrame(() => { if (gen === this.generation) this.scrollToLatest(); });
    };
  }

  private pendingText = '';
  private flushTimer?: number;

  private resetPartial() {
    clearTimeout(this.flushTimer);
    this.flushTimer = undefined;
    this.pendingText = '';
    this.partial.set('');
  }

  trackReading(log: HTMLElement) {
    // A growing reply can increase the gap without the reader scrolling up.
    if (log.scrollHeight - log.clientHeight - log.scrollTop <= 2) this.readingEarlier.set(false);
    else if (log.scrollTop < this.lastTop) this.readingEarlier.set(true);
    this.lastTop = log.scrollTop;
  }

  private scrollToLatest() {
    const log = this.transcript()?.nativeElement;
    if (!log || this.readingEarlier()) return;
    this.trackReading(log);
    if (!this.readingEarlier()) {
      log.scrollTop = log.scrollHeight;
      this.lastTop = log.scrollTop;
    }
  }

  latestReply(log: HTMLElement) {
    const reply = Array.from(log.querySelectorAll<HTMLElement>('article.reply')).at(-1);
    if (!reply) return;
    reply.focus({preventScroll: true});
    reply.scrollIntoView({block: 'start'});
    this.trackReading(log);
  }

  key(event: KeyboardEvent) {
    if (this.state() === 'Ready' && event.key === 'Enter' && !event.shiftKey && !event.isComposing) {
      event.preventDefault();
      void this.send();
    }
  }
}

bootstrapApplication(Chat, { providers: [provideHttpClient(withXsrfConfiguration({
  cookieName: '__Host-XSRF-TOKEN', headerName: 'X-XSRF-TOKEN'
}))] });
