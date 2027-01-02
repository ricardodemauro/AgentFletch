import { afterNextRender, Component, DestroyRef, ElementRef, inject, Injector, input, output, signal, viewChild } from '@angular/core';
import { DatePipe } from '@angular/common';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { firstValueFrom, Observable } from 'rxjs';

interface Draft {
  title: string; instruction: string; agent: string; timeout: number; catchUp: number; zone: string; time: string;
  days: number[]; gap: string; repeat: string; interval: number; anchor: string;
}
interface Catalog {
  scripts:boolean;
  agents: {id: string; minutes: number}[]; zones: string[]; more: boolean;
  rows: {id: string; title: string; agent: string; state: string; interval: number; days:number[];
    zone:string; time:string; next:string|null; last:Run|null}[];
}
interface Entry {
  briefing: string | null; action: string; recorded: string; version: number; revision: number; runId: string | null; run: Run | null;
  slots: {state: string; resolved: string}[]; misses: {from: string; until: string; includeEnd: boolean} | null;
}
interface Detail {
  draft: Draft; threadId: string; version: number; revision: number; state: string;
  script: {limit:number; reserved:number; blocked:boolean; now:string; permit:string|null; expires:string|null; valid:boolean}|null;
  rehearsal: boolean; available: boolean; history: Entry[]; earlier: number;
}
interface Run {
  thread: string; occurrence: string; run: string; revision: number; admitted: string;
  deadline: string | null; effectiveDeadline: string | null; status: string; toolPending: boolean;
  effectHold: boolean; modelCalls: number; toolCalls: number;
}
interface RunDetail extends Run {briefing: string | null}
interface Criteria {agent:string|null; day:string|null; manual:boolean|null}
interface RunPage {
  rows: {schedule:string; agent:string; title:string; manual:boolean; planned:string; run:Run}[];
  before:string|null;
}
interface Preview {effective: number; slots: {intended:string|null; local:string; utc:string; adjustment:string}[]}

@Component({selector: 'af-schedules', imports: [DatePipe], templateUrl: './schedules.html'})
export class Schedules {
  path = input.required<string>();
  open = output<string>();
  locked = output<void>();
  private http = inject(HttpClient);
  private life = inject(DestroyRef);
  private injector = inject(Injector);
  private conflictNotice = viewChild<ElementRef>('conflictNotice');
  private api = '/api/schedules';
  private operation = crypto.randomUUID();
  private original = '';
  id = '';
  runId = '';
  offset = 0;
  days = ['Sun','Mon','Tue','Wed','Thu','Fri','Sat'];
  catalog = signal<Catalog | null>(null);
  detail = signal<Detail | null>(null);
  run = signal<RunDetail | null>(null);
  preview = signal<Preview | null>(null);
  busy = signal(false);
  error = signal('');
  creating = signal(false);
  archive = signal(false);
  filter = signal('All');
  elapsed = false;
  weekdays(days: number[]) { return days.length === 7 ? 'Daily' : days.map(d => this.days[d]).join(', '); }
  labels: Record<string,string> = {
    ApproveScript:'Script grant issued', RevokeScript:'Script grant revoked', RetirePendingScript:'Stale request retired',
    Admit: 'Run admitted', AdvancePlan: 'Schedule advanced', Provision: 'Draft created', ConfirmRoot: 'Assignment saved',
    EditSchedule: 'Draft edited', PausePlanning: 'Planning paused', ArchiveSchedule: 'Archived',
    BeginPlanning: 'Planning started', ManualWake: 'Manual request recorded'
  };
  draft: Draft = {title:'', instruction:'', agent:'Outline', timeout:20, catchUp:60, zone:'UTC', time:'09:00',
    days:[0,1,2,3,4,5,6], gap:'shift', repeat:'earlier', interval:0,
    anchor:new Date(Date.now()+3600000).toISOString().slice(0,16)};

  ngOnInit() {
    const parts = this.path().split('/');
    this.id = parts[2] || '';
    this.runId = parts[4] || '';
    this.load();
  }

  private async request<T>(work: Observable<T>, accept: (data: T) => void, mutation?: 'create' | 'edit' | 'action') {
    if (this.busy()) return;
    this.busy.set(true);
    this.error.set('');
    try {
      const data = await firstValueFrom(work);
      if (!this.life.destroyed) accept(data);
    } catch (e) {
      if (this.life.destroyed) return;
      const code = e instanceof HttpErrorResponse ? e.status : 0;
      if (code === 401) return this.locked.emit();
      if (code === 409 && mutation === 'edit') {
        this.preview.set(null);
        this.draftConflict.set(true);
        afterNextRender(() => this.conflictNotice()?.nativeElement.focus(), {injector: this.injector});
        return;
      }
      this.error.set(code === 409 ? 'This draft changed in another tab. Refresh before editing again.'
        : code === 400 ? 'Check the title, instructions, time, days and time zone.'
        : code === 404 ? 'Schedule or run unavailable.'
        : mutation ? 'Save unconfirmed. Check schedules before trying again.' : 'Could not load. Refresh to reconnect.');
    } finally { this.busy.set(false); }
  }

  load(offset = 0) {
    void this.request(this.http.get<Catalog>(this.api + '/page/' + offset), catalog => {
      this.catalog.set(catalog);
      if (!this.id && !catalog.agents.some(a => a.id === this.draft.agent))
        this.draft.agent = catalog.agents[0].id;
      this.offset = offset;
      if (this.id) queueMicrotask(() => this.history());
    });
  }

  draftConflict = signal(false);
  history(end = 0, expectedVersion?: number) {
    void this.request(this.http.get<Detail>(this.api + '/' + this.id + '/history/' + end), detail => {
      const previous = this.detail();
      this.detail.set(detail);
      this.archive.set(false);
      if (expectedVersion !== undefined && this.dirty()) {
        // Safety actions refresh the ledger, never save or rebase an unsent edit.
        this.preview.set(null);
        if (detail.version !== expectedVersion || detail.revision !== previous?.revision ||
            !detail.available || detail.state !== 'Paused') this.draftConflict.set(true);
        return;
      }
      this.draft = {...detail.draft};
      this.elapsed = this.draft.interval > 0;
      this.original = JSON.stringify(this.draft);
      if (this.runId) queueMicrotask(() => this.request(
        this.http.get<RunDetail>(this.api + '/' + this.id + '/runs/' + this.runId), run => this.run.set(run)));
      else if (detail.available && detail.state === 'Paused') queueMicrotask(() => this.check());
    });
  }

  changed() { this.preview.set(null); this.error.set(''); }
  dirty() { return this.original !== JSON.stringify(this.draft); }
  toggle(day: number) {
    this.draft.days = this.draft.days.includes(day) ? this.draft.days.filter(d => d !== day) : [...this.draft.days,day].sort();
    this.changed();
  }
  check() {
    this.preview.set(null);
    if (this.elapsed && !this.draft.interval) return this.error.set('Choose a positive interval.');
    void this.request(this.http.post<Preview>(this.api + '/preview', this.draft), p => this.preview.set(p));
  }
  save() {
    if (this.draftConflict()) return;
    void this.request(this.http.post<{id:string}>(this.api + '/save', {
      id:this.id || null, operation:this.operation, version:this.detail()?.version ?? 0, draft:this.draft
    }), result => {
      this.operation = crypto.randomUUID();
      if (!this.id) this.open.emit('/schedules/' + result.id);
      else queueMicrotask(() => this.history());
    }, this.id ? 'edit' : 'create');
  }
  grantMinutes = 60;
  script(action:string, run?:string) {
    if (this.draftConflict() && action === 'run') return;
    const detail = this.detail()!;
    // Cancellation signals the current run without appending a schedule change.
    const expectedVersion = detail.version + (action === 'cancel' ? 0 : 1);
    void this.request(this.http.post(this.api + '/' + this.id + '/script/' + action, {
      operation:crypto.randomUUID(), version:detail.version, permit:detail.script!.permit, run,
      minutes:action==='approve' ? this.grantMinutes : undefined
    }), () => queueMicrotask(() => this.history(0, expectedVersion)), 'action');
  }
  change(action: string, run?: string) {
    void this.request(this.http.post(this.api + '/' + this.id + '/' + action,
      {operation:crypto.randomUUID(), version:this.detail()!.version, run}), () => queueMicrotask(() => this.history()), 'action');
  }
  executions = signal<RunPage | null>(null);
  outcome = signal('');
  outcomes = [['Completed','Completed'], ['Failed','Failed'], ['Cancelled','Cancelled'], ['TimedOut','Timed out'],
    ['TimeoutPending','Timeout requested'], ['RecoveryRequired','Recovery required'], ['Running','Running']];
  criteria: Criteria = {agent:null, day:null, manual:null};
  older = false;
  visibleRuns() {
    return this.executions()?.rows.filter(item => !this.outcome() || this.outcome() === item.run.status);
  }
  search(agent = '', day = '', cause = '') {
    this.browse(null, {agent:agent.trim() || null, day:day || null, manual:cause ? cause==='manual' : null});
  }
  browse(before: string | null = null, criteria = this.criteria) {
    void this.request(this.http.post<RunPage>(this.api + '/runs', {...criteria, schedule:this.id || null, before}), page => {
      this.criteria = criteria;
      this.older = !!before;
      this.executions.set(page);
    });
  }
  minutes(run: Run, end: string | null) {
    return end ? (Date.parse(end) - Date.parse(run.admitted)) / 60000 + ' min' : 'Unknown';
  }
  status(run: Run) {
    if (run.status === 'TimeoutPending') return 'Timeout requested · Waiting for ' + (run.toolPending ? 'tool' : 'run') + ' to stop';
    if (run.status === 'TimedOut') return 'Timed out';
    if (run.status === 'RecoveryRequired') return 'Recovery review required';
    return run.status;
  }
}
