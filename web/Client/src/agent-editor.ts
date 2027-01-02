import { ReadSample } from './read-sample';
import { afterNextRender, Component, DestroyRef, ElementRef, inject, Injector, input, output, signal, viewChild } from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';

interface Menu { aliases?:string[]; oneFile?: boolean; exportId?: string; alias: string; skills: string[]; generation: string }
interface Access { alias: string; skill: string }
interface Link { profileId: string; generation: string; target: string }
interface Provider { profileId: string; destination: string; generation: string; loopback: boolean; reviewedRead: boolean; readAdapter:string|null }
interface Review extends Access { link: Link | null; provider: Provider | null; ticket: string }
interface Summary { linked: boolean; destination: string | null; alias: string | null; skill: string | null; retired: boolean; id: string; name: string; revision: number; binding: string; profileId: string; archived: boolean }
interface Detail { agent: Summary; instructions: string }
interface Draft { name: string; instructions: string }
const api = '/api/definitions';
const profileId = 'outline-v1';

@Component({
  selector: 'af-agent-editor',
  imports: [ReadSample],
  templateUrl: './agent-editor.html'
})
export class AgentEditor {
  readonly once = 'owner-read-once-v1';
  result = output<string>();
  settingsAvailable = input(false);
  stale = input(false);
  readonly starters = [
    {name: 'Meeting notes', instructions: 'Turn the supplied notes into decisions, actions and open questions. Preserve stated owners and deadlines. Mark missing details as unknown.'},
    {name: 'Clear writing', instructions: 'Rewrite the supplied text in plain language. Keep names, dates, numbers and uncertainty intact. Briefly flag any ambiguity.'}
  ];
  closed = output<void>();
  changed = output<void>();
  expired = output<void>();
  private http = inject(HttpClient);
  private injector = inject(Injector);
  private destroy = inject(DestroyRef);
  private modal = viewChild.required<ElementRef<HTMLDialogElement>>('modal');
  link = signal<Link | null>(null);
  assignment() { return this.profile() === this.link()?.profileId ? this.link() : null; }
  provider = signal<Provider | null>(null);
  profile = signal(profileId);
  selected() { return this.profile() === this.provider()?.profileId ? this.provider() : null; }
  menu = signal<Menu | null>(null);
  access = signal<Access>({alias:'', skill:''});
  review = signal<Review | null>(null);
  agents = signal<Summary[]>([]);
  available = signal(false);
  busy = signal(false);
  notice = signal('');
  error = signal('');
  editing = signal(false);
  confirming = signal(false);
  saved = signal<Detail | null>(null);
  draft = signal<Draft>({name: '', instructions: ''});
  conflict = signal(false);
  latest = signal<Detail | null>(null);
  previous = signal<(Draft & Access & {destination?: string}) | null>(null);
  uncertain = signal(false);

  constructor() {
    afterNextRender(() => {
      this.modal().nativeElement.showModal();
      void this.list();
    });
  }

  private focus(selector: string) {
    afterNextRender(() => this.modal().nativeElement.querySelector<HTMLElement>(selector)?.focus(),
      {injector: this.injector});
  }

  describe(value?: (Access & {destination?: string}) | Summary) {
    if (value && 'profileId' in value && value.profileId === this.once) {
      return value.retired ? 'Reviewed README · access ended' : 'One reviewed read · ' + value.alias + '/README.md';
    }
    if (value && 'linked' in value && value.linked) return 'Linked Outline';
    return value?.destination || [value?.alias && 'Read files in ' + value.alias,
      value?.skill && 'Load ' + value.skill].filter(Boolean).join(' · ') || 'None';
  }

  dirty() {
    return this.profile() !== this.initial(this.saved()) || this.access().alias !== (this.saved()?.agent.alias ?? '') ||
      this.access().skill !== (this.saved()?.agent.skill ?? '') ||
      this.draft().name !== (this.saved()?.agent.name ?? '') ||
      this.draft().instructions !== (this.saved()?.instructions ?? '');
  }

  preventLeave() {
    if (this.busy()) return true;
    if (this.review()) { this.back(); return true; }
    if (this.confirming()) { this.confirm(false); return true; }
    if (this.editing() && (this.dirty() || this.previous())) {
      this.error.set('Choose Discard draft to leave without saving.');
      this.focus('[role=alert]');
      return true;
    }
    return false;
  }

  cancel(event: Event) {
    event.preventDefault();
    if (!this.preventLeave()) this.close();
  }

  close() {
    this.modal().nativeElement.close();
    this.closed.emit();
  }

  private async request<T>(url: string, body?: object): Promise<T | undefined> {
    if (this.busy()) return;
    this.busy.set(true);
    this.error.set('');
    this.notice.set('');
    try {
      const options = {timeout: 10000};
      const result = await firstValueFrom(body ? this.http.post<T>(url, body, options) : this.http.get<T>(url, options));
      if (!this.destroy.destroyed) return result;
    } catch (e) {
      if (this.destroy.destroyed) return;
      const status = e instanceof HttpErrorResponse ? e.status : 0;
      if (status === 401) { this.expired.emit(); return undefined; }
      this.review.set(null);
      if (status === 409 && e instanceof HttpErrorResponse && e.error?.code === 'review_expired') {
        this.error.set('Review expired or replaced in another tab. Review permissions again.');
      } else if (status === 409 && e instanceof HttpErrorResponse && e.error?.code === 'revision_conflict') {
        this.confirming.set(false);
        this.conflict.set(true);
        this.focus('#compare');
      } else if (status === 400 || status === 413) {
        this.error.set('Check the name and shorten the instructions before saving.');
      } else if (status === 403 || status === 409) {
        this.error.set('Access changed. Check the agent list before continuing.');
      } else if (url.endsWith('/review')) {
        this.error.set('Could not prepare the review. Nothing was saved. Check your connection and review again.');
      } else if (body) {
        this.uncertain.set(true);
        this.confirming.set(false);
        this.error.set('Save unconfirmed. Copy your draft and check the agent list before making another change.');
      } else this.error.set('Could not load agents. Check your connection and reload the list.');
      if (this.error()) this.focus('[role=alert]');
    } finally { this.busy.set(false); }
    return undefined;
  }

  async list(message = '') {
    this.editing.set(false);
    this.draft.set({name: '', instructions: ''});
    this.saved.set(null);
    this.previous.set(null);
    this.latest.set(null);
    this.confirming.set(false);
    this.agents.set([]);
    this.menu.set(null);
    this.available.set(false);
    const result = await this.request<{profiles: string[]; agents: Summary[]; menu: Menu | null; link: Link | null; provider: Provider | null}>(api);
    if (!result) return;
    this.agents.set(result.agents);
    this.menu.set(result.menu);
    this.link.set(result.link);
    this.provider.set(result.provider);
    this.available.set(result.profiles.includes(profileId));
    this.notice.set(message);
    this.focus('h2');
  }

  async edit(id?: string) {
    const detail = id ? await this.request<Detail>(api + '/' + id) : null;
    if (detail === undefined) return;
    this.begin(detail);
  }

  startFrom(source: Draft, copy = false) {
    if (this.busy() || !this.available()) return;
    this.begin(null);
    this.review.set(null);
    this.previous.set(null);
    this.draft.set({name: copy ? ('Copy of ' + source.name).slice(0,64).trimEnd() : source.name,
      instructions: source.instructions});
    this.notice.set(copy ? 'New draft. Only the name and instructions were copied. Review before saving.' :
      (this.provider() ? 'Template added. Choose a session model to use these instructions.' : 'Template added. Save locally and connect an eligible model later to use the instructions.'));
  }

  private initial(detail: Detail | null) {
    if (detail?.agent.profileId === this.once) return this.once;
    if (!detail?.agent.destination && !detail?.agent.linked) return profileId;
    return detail.agent.retired ? '' : detail.agent.profileId;
  }

  private begin(detail: Detail | null) {
    this.saved.set(detail);
    this.profile.set(this.initial(detail));
    this.access.set({alias: detail?.agent.alias ?? '', skill: detail?.agent.skill ?? ''});
    this.draft.set({name: detail?.agent.name ?? '', instructions: detail?.instructions ?? ''});
    this.conflict.set(false);
    this.uncertain.set(false);
    this.latest.set(null);
    this.editing.set(true);
    this.notice.set('');
    this.error.set('');
    this.focus('#agent-name');
  }

  async compare() {
    const result = await this.request<Detail>(api + '/' + this.saved()!.agent.id);
    if (result) {
      this.latest.set(result);
      this.focus('#comparison');
    }
  }

  reload() {
    this.previous.set({...this.draft(), ...this.access(), destination:this.assignment() ? 'Linked Outline' : this.selected()?.destination});
    this.begin(this.latest()!);
  }

  confirm(value: boolean) {
    this.confirming.set(value);
    this.focus(value ? '#keep-agent' : '#archive-agent');
  }

  back() {
    this.review.set(null);
    this.focus('#agent-name');
  }

  canRemoveReader() {
    const agent = this.saved()?.agent;
    // An ended reader has no visible alias or recipe left to deselect.
    return agent?.retired && agent.profileId === profileId && !this.dirty();
  }

  async save(action: 'edit' | 'archive' | 'removeReader' = 'edit') {
    const archive = action === 'archive';
    const base = this.saved()?.agent;
    if (this.busy() || this.conflict() || this.uncertain() || base?.archived ||
        (archive ? !base || !this.confirming() || this.dirty() : !this.available() || (action === 'removeReader' ? !this.canRemoveReader() : !this.dirty()))) return;
    const body = base ? {expectedBinding: base.binding} : {};
    const url = api + (base ? '/' + base.id : '');
    const scoped = !archive && (this.access().alias || this.access().skill);
    const provider = this.selected();
    const link = this.assignment();
    if (!archive && !this.profile()) return;
    if (!archive && provider && this.stale()) {
      this.error.set('Provider changed. Copy your draft and reload before requesting access.');
      this.focus('[role=alert]');
      return;
    }
    const once = this.menu()?.oneFile && this.access().alias;
    if (base?.profileId === this.once && !archive && !once) return;
    const fields = {...body, ...this.draft(), profileId:once ? this.once : this.profile(),
      ...(link ? {generation:link.generation, target:link.target} : {}),
      ...(provider ? {generation:provider.generation} : {}),
      ...(scoped ? {...this.access(), generation:this.menu()?.generation} : {})};
    if ((scoped || provider || link) && !archive && !this.review()) {
      const preview = await this.request<Review>(url + '/review', fields);
      if (preview) {
        this.review.set(preview);
        this.focus('#back-to-agent');
      }
      return;
    }
    const result = await this.request<Summary>(url + (archive ? '/archive' : ''),
      archive ? body : {...fields, ticket:this.review()?.ticket});
    if (!result) return;
    this.review.set(null);
    this.changed.emit();
    await this.list(archive ? 'Archived. Previous chats are read-only.' :
      once ? 'Saved. Review README access here to run once.' : 'Saved. Choose this agent in a new chat.');
  }
}
