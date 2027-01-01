import { afterNextRender, Component, DestroyRef, ElementRef, inject, Injector, output, signal, viewChild } from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';

interface Summary { id: string; name: string; revision: number; binding: string; profileId: string; archived: boolean }
interface Detail { agent: Summary; instructions: string }
interface Draft { name: string; instructions: string }
const api = '/api/definitions';
const profileId = 'outline-v1';

@Component({
  selector: 'af-agent-editor',
  templateUrl: './agent-editor.html'
})
export class AgentEditor {
  closed = output<void>();
  changed = output<void>();
  expired = output<void>();
  private http = inject(HttpClient);
  private injector = inject(Injector);
  private destroy = inject(DestroyRef);
  private modal = viewChild.required<ElementRef<HTMLDialogElement>>('modal');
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
  previous = signal<Draft | null>(null);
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

  dirty() {
    return this.draft().name !== (this.saved()?.agent.name ?? '') ||
      this.draft().instructions !== (this.saved()?.instructions ?? '');
  }

  cancel(event: Event) {
    event.preventDefault();
    if (this.busy()) return;
    if (this.confirming()) return this.confirm(false);
    if (this.editing() && (this.dirty() || this.previous())) {
      this.error.set('Choose Discard draft to leave without saving.');
      this.focus('[role=alert]');
      return;
    }
    this.close();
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
      if (status === 409 && e instanceof HttpErrorResponse && e.error?.code === 'revision_conflict') {
        this.confirming.set(false);
        this.conflict.set(true);
        this.focus('#compare');
      } else if (status === 400 || status === 413) {
        this.error.set('Check the name and shorten the instructions before saving.');
      } else if (status === 403 || status === 409) {
        this.error.set('Access changed. Check the agent list before continuing.');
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
    this.available.set(false);
    const result = await this.request<{profiles: string[]; agents: Summary[]}>(api);
    if (!result) return;
    this.agents.set(result.agents);
    this.available.set(result.profiles.includes(profileId));
    this.notice.set(message);
    this.focus('h2');
  }

  async edit(id?: string) {
    const detail = id ? await this.request<Detail>(api + '/' + id) : null;
    if (detail === undefined) return;
    this.begin(detail);
  }

  private begin(detail: Detail | null) {
    this.saved.set(detail);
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
    this.previous.set(this.draft());
    this.begin(this.latest()!);
  }

  confirm(value: boolean) {
    this.confirming.set(value);
    this.focus(value ? '#keep-agent' : '#archive-agent');
  }

  async save(archive: boolean) {
    const base = this.saved()?.agent;
    if (this.busy() || this.conflict() || this.uncertain() || base?.archived ||
        (archive ? !base || !this.confirming() || this.dirty() : !this.available() || !this.dirty())) return;
    const body = base ? {expectedBinding: base.binding} : {};
    const result = await this.request<Summary>(api + (base ? '/' + base.id : '') + (archive ? '/archive' : ''),
      archive ? body : {...body, ...this.draft(), profileId});
    if (!result) return;
    this.changed.emit();
    await this.list(archive ? 'Archived. Previous chats are read-only.' :
      'Saved. Choose this agent in a new chat.');
  }
}
