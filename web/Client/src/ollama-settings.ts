import { Component, inject, input, output, signal } from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';

@Component({
  selector: 'af-ollama-settings',
  template: `
    <button (click)="settings.showModal()">Ollama Cloud · {{configured() ? 'Key set' : 'Set up'}}</button>
    <dialog #settings aria-labelledby="cloud-title" (close)="secret.value = ''; consent.checked = false"
        (cancel)="saving() && $event.preventDefault()">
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
        <button [disabled]="saving()" (click)="change(secret, false)">Remove key from session</button>
      }
      <label>Ollama API key
        <input #secret type="password" maxlength="512" autocomplete="off" autocapitalize="off" spellcheck="false">
      </label>
      <label><input #consent type="checkbox"> I allow sends to Ollama Cloud with GPT-OSS 120B for this session.</label>
      <p role="alert">{{problem()}}</p>
      <button class="primary" [disabled]="saving()" (click)="change(secret, true, consent.checked)">
        {{configured() ? 'Replace session key' : 'Use for this session'}}
      </button>
      <button [disabled]="saving()" (click)="settings.close()">Close</button>
    </dialog>
  `,
  styles: `
    dialog { max-width:min(92vw,32rem); border:1px solid #b7ccc5; border-radius:14px; padding:1.25rem;
      color:inherit; overflow-wrap:anywhere; max-height:88dvh }
    dialog::backdrop { background:#14262066 }
    dialog h2 { margin:0; font-size:1.1rem; text-transform:none; letter-spacing:normal }
    label { display:block; margin-top:1rem }
    input[type=password],button { width:100% }
    input[type=password] { display:block; font-size:16px }
    input[type=checkbox] { width:1.1rem; height:1.1rem; vertical-align:middle }
    [role=alert] { color:#99311e }
  `
})
export class OllamaSettings {
  revision = input.required<string>();
  configured = input.required<boolean>();
  changed = output<void>();
  expired = output<void>();
  saving = signal(false);
  problem = signal('');
  private http = inject(HttpClient);

  async change(field: HTMLInputElement, enable: boolean, consent = false) {
    if (this.saving()) return;
    if (enable && (!consent || !field.value)) {
      this.problem.set('Enter a key and confirm the provider and model before saving.');
      return;
    }
    this.saving.set(true);
    this.problem.set('');
    const revision = this.revision();
    const body = enable ? {revision, action: 'enable', route: 'v1/session-ollama/gpt-oss:120b', consent, key: field.value}
      : {revision, action: 'remove'};
    field.value = '';
    try {
      await firstValueFrom(this.http.post('/api/ollama', body, {timeout: 10000}));
      this.changed.emit();
    } catch (error) {
      if (error instanceof HttpErrorResponse && error.status === 401) this.expired.emit();
      else this.problem.set(error instanceof HttpErrorResponse && error.status === 400
        ? 'Check the API key format. The previous setting is unchanged.'
        : 'Change unconfirmed. Reload and check the session before sending or changing anything else.');
    } finally { this.saving.set(false); }
  }
}
