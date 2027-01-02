import { Component, ElementRef, viewChild, inject, input, output, signal } from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';

interface Installed { route: string; model: string; digest: string }

@Component({
  selector: 'af-ollama-settings',
  template: `
    <button (click)="settings.showModal()">
      <svg class="icon" aria-hidden="true" viewBox="0 0 24 24"><path d="M3 7h4m4 0h10M3 17h10m4 0h4"/><circle cx="9" cy="7" r="2"/><circle cx="15" cy="17" r="2"/></svg>
      {{loopback() ? 'Ollama loopback' : 'Ollama Cloud'}} · {{configured() && loopback() ? 'On' : configured() ? 'Key set' : 'Set up'}}</button>
    <dialog #settings aria-labelledby="cloud-title" (close)="clearKey(); reset(); consent.checked = false"
        (cancel)="saving() && $event.preventDefault()">
      @if (loopback()) {
        <h2 id="cloud-title">Ollama loopback</h2>
        <p>Locality unverified. Use only your trusted Ollama daemon with cloud disabled and outbound traffic blocked.
          AgentFletch cannot verify those settings. A daemon could forward data and incur charges.</p>
        <p>Checking reads the tag list at 127.0.0.1:11434 without a key, download or inference.
          Each send rechecks the digest and shares messages, history and agent instructions with that endpoint.
          AgentFletch saves chats here and collects no analytics.</p>
        <p>Copy drafts first. Removing, replacing, signing out, expiry or restart retires these chats to read-only.
          Already sent requests cannot be recalled.</p>
        @if (configured()) {
          <p>Current session · {{model()}}</p>
          <button [disabled]="saving()" (click)="change(false)">Remove loopback from session</button>
        }
        <p>Supports llama3.2:1b and llama3.2:3b for Assistant and Editor. Only 1b supports saved agents.</p>
        <button [disabled]="saving()" (click)="consent.checked = false; inspect()">Check installed models</button>
        @if (installed().length) {
          <label>Installed model
            <select [disabled]="saving()" (change)="consent.checked = false; choose($any($event.target).value)">
              <option value="" selected disabled>Choose a tag</option>
              @for (item of installed(); track item.route) {
                <option [value]="item.route">{{item.model}}</option>
              }
            </select>
          </label>
        }
        @if (choice(); as item) {
          <p>Confirm {{item.model}} with this daemon digest</p>
          <code>{{item.digest}}</code>
        }
      } @else {
      <h2 id="cloud-title">Ollama Cloud · GPT-OSS 120B</h2>
      <p>Bring your own LLM. Keep your own data.</p>
      <p>AgentFletch saves chats on this computer and collects no analytics. Assistant, Editor and
        separately approved saved agents can use this cloud session. Sending shares your message,
        recent chat history, agent name, ID and instructions with ollama.com, along with the model ID,
        generation settings and your API key for authentication. Charges may apply.</p>
      <p>Ollama says it processes cloud content transiently without training and collects account and usage
        metadata. Review its current policy at <code>ollama.com/privacy</code>.</p>
      <p>The local host holds your key in memory until sign-out, expiry, removal or restart.
        Saving reloads this tab without contacting Ollama. Copy unsent drafts first.</p>
      @if (configured()) {
        <p>Key set · Access unverified. Replacing or removing it retires these cloud chats to read-only.
          Requests already sent may still be billed. To invalidate a key at Ollama, revoke it there.</p>
        <button [disabled]="saving()" (click)="change(false)">Remove key from session</button>
      }
      <label>Ollama API key
        <input #secret type="password" maxlength="512" autocomplete="off" autocapitalize="off" spellcheck="false">
      </label>
      }
      <label><input #consent type="checkbox" [disabled]="saving() || (loopback() && !choice())"> {{loopback() ? 'I checked cloud is disabled and approve this exact tag and digest for this session.' : 'I allow sends to Ollama Cloud with GPT-OSS 120B for this session.'}}</label>
      <p role="alert">{{problem()}}</p>
      <button class="primary" [disabled]="saving() || (loopback() && !choice())" (click)="change(true, consent.checked)">
        {{loopback() ? 'Use selected model' : configured() ? 'Replace session key' : 'Use for this session'}}
      </button>
      <button [disabled]="saving()" (click)="settings.close()">Close</button>
    </dialog>
  `
})
export class OllamaSettings {
  loopback = input.required<boolean>();
  revision = input.required<string>();
  configured = input.required<boolean>();
  model = input.required<string>();
  changed = output<void>();
  expired = output<void>();
  saving = signal(false);
  problem = signal('');
  private http = inject(HttpClient);

  private secret = viewChild<ElementRef<HTMLInputElement>>('secret');
  clearKey() {
    const field = this.secret()?.nativeElement;
    if (field) field.value = '';
  }

  installed = signal<Installed[]>([]);
  choice = signal<Installed | undefined>(undefined);

  reset() {
    this.installed.set([]);
    this.choice.set(undefined);
    this.problem.set('');
  }

  choose(route: string) {
    this.choice.set(this.installed().find(item => item.route === route));
  }

  async inspect() {
    if (this.saving() || !this.loopback()) return;
    this.reset();
    this.saving.set(true);
    try {
      this.installed.set(await firstValueFrom(this.http.post<Installed[]>('/api/ollama',
        {revision: this.revision(), action: 'inspect'}, {timeout: 10000})));
    } catch (error) {
      if (error instanceof HttpErrorResponse && error.status === 401) this.expired.emit();
      else this.problem.set('Cannot verify supported models. Check the daemon and reload this page. No change saved.');
    } finally { this.saving.set(false); }
  }

  async change(enable: boolean, consent = false) {
    const item = this.choice();
    if (enable && this.loopback() && !item) return;
    const key = this.secret()?.nativeElement.value;
    if (this.saving()) return;
    if (enable && (!consent || (!this.loopback() && !key))) {
      this.problem.set(this.loopback() ? 'Confirm the loopback conditions before saving.' : 'Enter a key and confirm the provider and model before saving.');
      return;
    }
    this.saving.set(true);
    this.problem.set('');
    const revision = this.revision();
    const body = enable && this.loopback() ? {revision, action: 'enable', route: item!.route, digest: item!.digest, consent}
      : enable ? {revision, action: 'enable', route: 'v1/session-ollama/gpt-oss:120b', consent, key}
      : {revision, action: 'remove'};
    this.clearKey();
    try {
      await firstValueFrom(this.http.post('/api/ollama', body, {timeout: 10000}));
      this.changed.emit();
    } catch (error) {
      if (error instanceof HttpErrorResponse && error.status === 401) this.expired.emit();
      else if (this.loopback() && error instanceof HttpErrorResponse && [400,422].includes(error.status))
        this.problem.set('Cannot verify the installed tag. Check installed models again. No change saved.')
      else this.problem.set(error instanceof HttpErrorResponse && error.status === 400
        ? 'Check the API key format. The previous setting is unchanged.'
        : 'Change unconfirmed. Reload and check the session before sending or changing anything else.');
    } finally { this.saving.set(false); }
  }
}
