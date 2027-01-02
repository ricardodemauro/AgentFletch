import { Component, DestroyRef, inject, input, output, signal } from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';

interface Offer { aliases?:string[]; oneFile?:boolean; exportId?:string; alias:string; skills:string[] }
interface HostStatus { container:boolean; logs:boolean; telemetry:boolean }
interface Access {
  agent:string; display?:string; workspace:string|null; direct:string;
  skills:{id:string; label:string; scope:string}[];
}

@Component({
  selector: 'af-access-settings',
  templateUrl: './access-settings.html'
})
export class AccessSettings {
  page = input.required<string>();
  agents = input.required<Access[]>();
  expires = input.required<string>();
  manage = output<void>();
  expired = output<void>();
  private http = inject(HttpClient);
  private destroy = inject(DestroyRef);
  reviewed = signal<string[]>([]);
  menu = signal<Offer|null>(null);
  host = signal<HostStatus|null>(null);
  status = signal<'loading'|'ready'|'failed'>('loading');

  assignments() {
    return this.agents().filter(a => this.page() === 'skills' ? a.skills.length : a.workspace);
  }

  private load = 0;
  async ngOnChanges() {
    const load = ++this.load;
    this.status.set('loading');
    try {
      const options = {timeout:10000};
      if (this.page() === 'system') {
        this.host.set(await firstValueFrom(this.http.get<HostStatus>('/api/system', options)));
      } else {
        const definitions = await firstValueFrom(this.http.get<{menu:Offer|null;agents:{name:string;revision:number;retired:boolean;profileId:string;alias:string|null}[]}>('/api/definitions', options));
        if (load !== this.load) return;
        this.menu.set(definitions.menu);
        this.reviewed.set(definitions.agents.filter(a => !a.retired && a.profileId === 'owner-read-once-v1')
          .map(a => a.name + ' · revision ' + a.revision + ' · ' + a.alias + '/README.md'));
      }
      this.status.set('ready');
    } catch (e) {
      if (this.destroy.destroyed || load !== this.load) return;
      if (e instanceof HttpErrorResponse && e.status === 401) this.expired.emit();
      else this.status.set('failed');
    }
  }
}
