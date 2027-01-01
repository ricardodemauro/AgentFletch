import { Component, ElementRef, viewChild, inject, input, output, signal } from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';

@Component({
  selector: 'af-ollama-settings',
  template: `
    <button (click)="settings.showModal()">{{loopback() ? 'Ollama loopback' : 'Ollama Cloud'}} · {{configured() && loopback() ? 'On' : configured() ? 'Key set' : 'Set up'}}</button>
    <dialog #settings aria-labelledby="cloud-title" (close)="clearKey(); consent.checked = false"
        (cancel)="saving() && $event.preventDefault()">
      @if (loopback()) {
        <h2 id="cloud-title">Ollama loopback · llama3.2:1b</h2>
        <p>Locality unverified. Use only your trusted Ollama daemon with cloud disabled and outbound traffic blocked.
          AgentFletch cannot verify those settings. A daemon could forward data and incur charges.</p>
        <p>Setup checks the installed tag at 127.0.0.1:11434 without a key, download or inference.
          Each send rechecks the digest and shares messages, history and agent instructions with that endpoint.
          AgentFletch saves chats here and collects no analytics.</p>
        <p>Copy drafts first. Removing, rechecking, signing out, expiry or restart retires these chats to read-only.
          Already sent requests cannot be recalled.</p>
        @if (configured()) {
          <button [disabled]="saving()" (click)="change(false)">Remove loopback from session</button>
        }
      } @else {
      <h2 id="cloud-title">Ollama Cloud · GPT-OSS 120B</h2>
      <p>Bring your own LLM. Keep your own data.</p>
      <p>AgentFletch saves chats on this computer and collects no analytics. With Assistant or Editor,
        sending shares your message, prior chat text and agent instructions with ollama.com, along with
        the model ID and your API key for authentication. Charges may apply.</p>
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
      <label><input #consent type="checkbox"> {{loopback() ? 'I checked cloud is disabled and allow this session to use llama3.2:1b on loopback.' : 'I allow sends to Ollama Cloud with GPT-OSS 120B for this session.'}}</label>
      <p role="alert">{{problem()}}</p>
      <button class="primary" [disabled]="saving()" (click)="change(true, consent.checked)">
        {{loopback() ? 'Check tag and use for this session' : configured() ? 'Replace session key' : 'Use for this session'}}
      </button>
      <button [disabled]="saving()" (click)="settings.close()">Close</button>
    </dialog>
  `
})
export class OllamaSettings {
  loopback = input.required<boolean>();
  revision = input.required<string>();
  configured = input.required<boolean>();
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

  async change(enable: boolean, consent = false) {
    const key = this.secret()?.nativeElement.value;
    if (this.saving()) return;
    if (enable && (!consent || (!this.loopback() && !key))) {
      this.problem.set(this.loopback() ? 'Confirm the loopback conditions before saving.' : 'Enter a key and confirm the provider and model before saving.');
      return;
    }
    this.saving.set(true);
    this.problem.set('');
    const revision = this.revision();
    const body = enable && this.loopback() ? {revision, action: 'enable', route: 'v1/loopback-ollama/llama3.2:1b', consent}
      : enable ? {revision, action: 'enable', route: 'v1/session-ollama/gpt-oss:120b', consent, key}
      : {revision, action: 'remove'};
    this.clearKey();
    try {
      await firstValueFrom(this.http.post('/api/ollama', body, {timeout: 10000}));
      this.changed.emit();
    } catch (error) {
      if (error instanceof HttpErrorResponse && error.status === 401) this.expired.emit();
      else if (this.loopback() && error instanceof HttpErrorResponse && [400,422].includes(error.status))
        this.problem.set('Cannot verify the installed tag. Check the daemon and local llama3.2:1b metadata. No change saved.')
      else this.problem.set(error instanceof HttpErrorResponse && error.status === 400
        ? 'Check the API key format. The previous setting is unchanged.'
        : 'Change unconfirmed. Reload and check the session before sending or changing anything else.');
    } finally { this.saving.set(false); }
  }
}
