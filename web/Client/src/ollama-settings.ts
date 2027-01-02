import { Component, ElementRef, viewChild, inject, input, output, signal } from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';

interface Installed { route: string; model: string; digest: string }

@Component({
  selector: 'af-ollama-settings',
  template: `
    <button (click)="settings.showModal()">
      <svg class="icon" aria-hidden="true" viewBox="0 0 24 24"><path d="M3 7h4m4 0h10M3 17h10m4 0h4"/><circle cx="9" cy="7" r="2"/><circle cx="15" cy="17" r="2"/></svg>
      {{google() ? 'Google Gemini' : loopback() ? 'Ollama loopback' : 'Ollama Cloud'}} · {{configured() && loopback() ? 'On' : configured() ? 'Key set' : 'Set up'}}</button>
    <dialog #settings [attr.aria-label]="google() ? 'Google Gemini' : loopback() ? 'Ollama loopback' : 'Ollama Cloud'" (close)="clearKey(); reset(); consent.checked = false"
        (cancel)="saving() && $event.preventDefault()">
      @if (loopback()) {
        <h2>Ollama loopback</h2>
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
      @if (google(); as models) {
        <h2>Google Gemini Developer API</h2>
        <p>Assistant, Editor and separately approved saved agents send messages, recent history,
          agent name, ID and instructions to generativelanguage.googleapis.com. Ordinary chat is text only. Reviewed file sharing requires separate approval in Agents.</p>
        <p>For eligible adults in supported regions using Gemini professionally. Paid service required
          for users in the EEA, UK and Switzerland. Charges and quotas may apply.</p>
        <p>Unpaid content may be reviewed by humans and used to improve Google products.
          Never send sensitive information. Google says paid content is not used for product improvement,
          but retains prompts, context and output for 55 days for abuse, security and legal checks.
          This is not a limit on all unpaid processing.
          <a href="https://aistudio.google.com/docs/usage-policies#how-we-handle-data" target="_blank" rel="noopener noreferrer">Data handling</a>
          · <a href="https://aistudio.google.com/docs/terms#data-use-paid" target="_blank" rel="noopener noreferrer">Terms</a>.</p>
        <p>Use an AI Studio authorization key. Saving does not verify access or tier.
          <a href="https://aistudio.google.com/docs/api-key" target="_blank" rel="noopener noreferrer">Key setup</a>.
          AgentFletch collects no analytics.</p>
        <p>Chats stay on this computer too. The host holds the key in memory for authentication until
          removal, sign-out, expiry or restart. Saving reloads this tab without contacting Google. Copy drafts first.</p>
        @if (configured()) {
          <p>{{model()}} · Access unverified. Replacing or removing retires chats to read-only.
            Sent requests may still be billed. Revoke the key at Google to invalidate it.</p>
          <button [disabled]="saving()" (click)="change(false)">Remove key from session</button>
        }
        <label>Google model
          <select [value]="selected()" (change)="selected.set($any($event.target).value); consent.checked = false; invalidate()" [disabled]="saving()">
            <option value="" disabled selected>Choose a model</option>
            @for (item of models; track item.id) { <option [value]="item.id">{{item.model}}</option> }
          </select>
        </label>
      } @else {
      <h2>Ollama Cloud · GPT-OSS 120B</h2>
      <p>Bring your own LLM. Keep your own data.</p>
      <p>AgentFletch saves chats on this computer and collects no analytics. Assistant, Editor and
        separately approved saved agents can use this cloud session. Sending shares your message,
        recent chat history, agent name, ID and instructions with ollama.com, along with the model ID,
        generation settings and your API key for authentication. Charges may apply.</p>
      @if (unified()) {
        <p>Ordinary chat is text only. If a reviewed workspace is registered, a separate approval in Agents
          can send the displayed file line, digest and tool exchange to this model. Saving a key grants no file access.</p>
      }
      <p>Ollama says it processes cloud content transiently without training and collects account and usage
        metadata. Model access remains unverified. Review its current policy at <code>ollama.com/privacy</code>.</p>
      <p>The local host holds your key in memory until sign-out, expiry, removal or restart.
        Saving reloads this tab without contacting Ollama. Copy unsent drafts first.</p>
      @if (configured()) {
        <p>Key set · Access unverified. Replacing or removing it retires these cloud chats to read-only.
          Requests already sent may still be billed. To invalidate a key at Ollama, revoke it there.</p>
        <button [disabled]="saving()" (click)="change(false)">Remove key from session</button>
      }
      }
      <label>{{google() ? 'Gemini' : 'Ollama'}} API key
        <input #secret (input)="invalidate(); consent.checked = false" type="password" maxlength="512" autocomplete="off" autocapitalize="off" spellcheck="false">
      </label>
      }
      @if (google()) {
        <p>Test sends this draft key in a header and the selected model name to Google. No chat or generation. By testing you accept Google’s terms. Nothing is saved.</p>
        <button [disabled]="!selected() || checking() || saving()" (click)="testModel()">Test model visibility</button>
        <p role="status">{{checking() ? 'Checking model metadata…' : result()}}</p>
      }
      @if (unified()) {
        <p>This becomes the default for new Assistant and Editor chats. Only the model choice survives restart.
          Saving replaces any active connection and makes its chats read-only. Already sent requests may still be billed.
          Saving reloads this tab. Copy unsent drafts first.</p>
      }
      <label><input #consent type="checkbox" [disabled]="saving() || (!!google() && !selected()) || (loopback() && !choice())"> {{google() ? 'I agree to Google’s terms and allow sends to my selected Gemini model for this session.' : loopback() ? 'I checked cloud is disabled and approve this exact tag and digest for this session.' : 'I allow sends to Ollama Cloud with GPT-OSS 120B for this session.'}}</label>
      <p role="alert">{{problem()}}</p>
      <button class="primary" [disabled]="saving() || (!!google() && !selected()) || (loopback() && !choice())" (click)="change(true, consent.checked)">
        {{loopback() ? 'Use selected model' : configured() ? 'Replace session key' : 'Use for this session'}}
      </button>
      <button [disabled]="saving()" (click)="settings.close()">Close</button>
    </dialog>
  `
})
export class OllamaSettings {
  unified = input(false);
  google = input<{id:string; label:string; model:string}[]>();
  selected = signal('');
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
  private attempt = 0;
  checking = signal(false);
  result = signal('');
  invalidate() {
    this.attempt++;
    this.result.set('');
  }

  async testModel() {
    const field = this.secret()?.nativeElement;
    if (!this.google() || this.checking() || this.saving() || !this.selected() || !field) return;
    this.invalidate();
    if (!field.value) { this.result.set('Enter a draft key to test.'); return; }
    const attempt = this.attempt;
    const body = {action:'inspectGoogle', route:this.selected(), key:field.value, revision:this.revision(), consent:true};
    const current = () => this.attempt === attempt && field.value === body.key &&
      this.selected() === body.route && this.revision() === body.revision && field.isConnected;
    this.checking.set(true);
    const unavailable = 'Model visibility unverified. Check the key and model. Nothing saved.';
    try {
      const result = await firstValueFrom(this.http.post<{visible:boolean}>(
        this.unified() ? '/api/provider' : '/api/gemini', body, {timeout:8000}));
      if (current()) this.result.set(result?.visible === true
        ? 'Model metadata visible. Inference, entitlement, billing and privacy are unverified. Nothing saved.'
        : unavailable);
    } catch (error) {
      if (current()) {
        if (error instanceof HttpErrorResponse && error.status === 401) this.expired.emit();
        else this.result.set(unavailable);
      }
    } finally { this.checking.set(false); }
  }

  clearKey() {
    this.invalidate();
    const field = this.secret()?.nativeElement;
    if (field) field.value = '';
  }

  installed = signal<Installed[]>([]);
  choice = signal<Installed | undefined>(undefined);

  reset() {
    this.selected.set('');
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
      this.installed.set(await firstValueFrom(this.http.post<Installed[]>(this.unified() ? '/api/provider' : '/api/ollama',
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
      : enable ? {revision, action: 'enable', route: this.google() ? this.selected() : 'v1/session-ollama/gpt-oss:120b', consent, key}
      : {revision, action: 'remove'};
    this.clearKey();
    try {
      await firstValueFrom(this.http.post(this.unified() ? '/api/provider' : this.google() ? '/api/gemini' : '/api/ollama', body, {timeout: 10000}));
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
