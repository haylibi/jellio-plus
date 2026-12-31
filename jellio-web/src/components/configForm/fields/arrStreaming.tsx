import type { FC, ReactNode } from 'react';
import { useEffect, useState } from 'react';
import { CheckCircle2, Loader2, Save, XCircle } from 'lucide-react';
import { Button } from '@/components/ui/button.tsx';
import { Input } from '@/components/ui/input.tsx';
import { Label } from '@/components/ui/label.tsx';
import {
  getArrSettings,
  saveArrSettings,
  testArrSettings,
  type ArrSettingsUpdate,
  type ArrTestResult,
  type ArrServiceTest,
} from '@/services/backendService';

interface Props {
  accessToken: string;
}

const emptySettings: ArrSettingsUpdate = {
  enabled: false,
  radarrUrl: '',
  radarrApiKey: '',
  radarrRootFolder: '',
  sonarrUrl: '',
  sonarrApiKey: '',
  sonarrRootFolder: '',
  sonarrAnimeRootFolder: '',
  qbittorrentUrl: '',
  qbittorrentUsername: '',
  qbittorrentPassword: '',
  qbittorrentPathMap: '',
  profiles: [],
};

const selectClass =
  'dark:bg-input/30 border-input h-9 w-full rounded-md border bg-transparent px-3 py-1 text-base shadow-xs outline-none md:text-sm focus-visible:border-ring focus-visible:ring-ring/50 focus-visible:ring-[3px]';

const Field: FC<{ label: string; hint?: string; children: ReactNode }> = ({ label, hint, children }) => (
  <div className="flex flex-col gap-1">
    <Label>{label}</Label>
    {children}
    {hint && <p className="text-muted-foreground text-xs">{hint}</p>}
  </div>
);

const Status: FC<{ result?: ArrServiceTest }> = ({ result }) => {
  if (!result) return null;
  return result.ok ? (
    <span className="flex items-center gap-1 text-xs text-green-500">
      <CheckCircle2 className="h-3 w-3" /> Connected
    </span>
  ) : (
    <span className="flex items-center gap-1 text-xs text-red-500">
      <XCircle className="h-3 w-3" /> {result.error}
    </span>
  );
};

const FolderSelect: FC<{ value: string; folders?: string[]; onChange: (v: string) => void }> = ({ value, folders, onChange }) => {
  const options = Array.from(new Set([...(folders ?? []), ...(value ? [value] : [])]));
  return (
    <select className={selectClass} value={value} onChange={(e) => onChange(e.target.value)}>
      <option value="">Automatic</option>
      {options.map((f) => (
        <option key={f} value={f}>
          {f}
        </option>
      ))}
    </select>
  );
};

export const ArrStreamingFieldset: FC<Props> = ({ accessToken }) => {
  const [settings, setSettings] = useState<ArrSettingsUpdate>(emptySettings);
  const [saved, setSaved] = useState({ radarrKey: false, sonarrKey: false, qbitPassword: false });
  const [available, setAvailable] = useState(true);
  const [test, setTest] = useState<ArrTestResult | null>(null);
  const [busy, setBusy] = useState<'test' | 'save' | null>(null);
  const [message, setMessage] = useState<string | null>(null);

  useEffect(() => {
    getArrSettings(accessToken)
      .then((s) => {
        setSettings({ ...emptySettings, ...s, radarrApiKey: '', sonarrApiKey: '', qbittorrentPassword: '' });
        setSaved({ radarrKey: s.hasRadarrApiKey, sonarrKey: s.hasSonarrApiKey, qbitPassword: s.hasQbittorrentPassword });
      })
      .catch(() => setAvailable(false));
  }, [accessToken]);

  if (!available) return null;

  const set = <K extends keyof ArrSettingsUpdate>(key: K, value: ArrSettingsUpdate[K]) =>
    setSettings((s) => ({ ...s, [key]: value }));

  const allProfiles = Array.from(
    new Set([...(test?.radarr.profiles ?? []), ...(test?.sonarr.profiles ?? []), ...settings.profiles]),
  ).sort();

  const toggleProfile = (name: string) =>
    set('profiles', settings.profiles.includes(name) ? settings.profiles.filter((p) => p !== name) : [...settings.profiles, name]);

  const runTest = async () => {
    setBusy('test');
    setMessage(null);
    try {
      setTest(await testArrSettings(settings, accessToken));
    } catch {
      setMessage('Connection test failed.');
    } finally {
      setBusy(null);
    }
  };

  const save = async () => {
    setBusy('save');
    setMessage(null);
    try {
      await saveArrSettings(settings, accessToken);
      setSaved({
        radarrKey: saved.radarrKey || !!settings.radarrApiKey,
        sonarrKey: saved.sonarrKey || !!settings.sonarrApiKey,
        qbitPassword: saved.qbitPassword || !!settings.qbittorrentPassword,
      });
      setSettings((s) => ({ ...s, radarrApiKey: '', sonarrApiKey: '', qbittorrentPassword: '' }));
      setMessage('Saved to Jellyfin.');
    } catch {
      setMessage('Saving failed.');
    } finally {
      setBusy(null);
    }
  };

  const secretPlaceholder = (has: boolean, what: string) => (has ? `saved (leave empty to keep)` : `paste ${what}`);

  return (
    <fieldset className="rounded-lg border p-2">
      <legend className="px-1 text-base font-medium">Play while downloading (Radarr / Sonarr)</legend>
      <div className="flex items-center justify-between py-2">
        <div>
          <Label>Enable</Label>
          <p className="text-muted-foreground text-sm">
            Offer one stream per quality profile for titles you don't have yet; Jellio grabs the release and streams it while qBittorrent downloads.
          </p>
        </div>
        <input type="checkbox" className="h-4 w-4" checked={settings.enabled} onChange={(e) => set('enabled', e.target.checked)} />
      </div>

      {settings.enabled && (
        <div className="flex flex-col gap-4">
          <div className="grid grid-cols-1 gap-3 md:grid-cols-2">
            <Field label="Radarr URL" hint='Include the URL base, e.g. "http://radarr:7878/radarr".'>
              <Input value={settings.radarrUrl} placeholder="http://radarr:7878" onChange={(e) => set('radarrUrl', e.target.value)} />
            </Field>
            <Field label="Radarr API key">
              <Input type="password" value={settings.radarrApiKey} placeholder={secretPlaceholder(saved.radarrKey, 'API key')} onChange={(e) => set('radarrApiKey', e.target.value)} />
            </Field>
            <Field label="Sonarr URL" hint='e.g. "http://sonarr:8989/sonarr".'>
              <Input value={settings.sonarrUrl} placeholder="http://sonarr:8989" onChange={(e) => set('sonarrUrl', e.target.value)} />
            </Field>
            <Field label="Sonarr API key">
              <Input type="password" value={settings.sonarrApiKey} placeholder={secretPlaceholder(saved.sonarrKey, 'API key')} onChange={(e) => set('sonarrApiKey', e.target.value)} />
            </Field>
            <Field label="qBittorrent WebUI URL" hint="The address Jellyfin can reach qBittorrent on.">
              <Input value={settings.qbittorrentUrl} placeholder="http://qbittorrent:8080" onChange={(e) => set('qbittorrentUrl', e.target.value)} />
            </Field>
            <div className="grid grid-cols-2 gap-3">
              <Field label="Username">
                <Input value={settings.qbittorrentUsername} onChange={(e) => set('qbittorrentUsername', e.target.value)} />
              </Field>
              <Field label="Password">
                <Input type="password" value={settings.qbittorrentPassword} placeholder={secretPlaceholder(saved.qbitPassword, 'password')} onChange={(e) => set('qbittorrentPassword', e.target.value)} />
              </Field>
            </div>
            <Field label="Path map (optional)" hint='Only if qBittorrent and Jellyfin see the downloads under different paths: "/qbit/path=/jellyfin/path".'>
              <Input value={settings.qbittorrentPathMap} onChange={(e) => set('qbittorrentPathMap', e.target.value)} />
            </Field>
          </div>

          <div className="flex flex-wrap items-center gap-3">
            <Button type="button" variant="outline" onClick={runTest} disabled={busy !== null}>
              {busy === 'test' && <Loader2 className="mr-2 h-4 w-4 animate-spin" />}
              Test connections &amp; load folders
            </Button>
            {test && (
              <div className="flex flex-col gap-1">
                <div className="flex items-center gap-2 text-xs">Radarr: <Status result={test.radarr} /></div>
                <div className="flex items-center gap-2 text-xs">Sonarr: <Status result={test.sonarr} /></div>
                <div className="flex items-center gap-2 text-xs">qBittorrent: <Status result={test.qbittorrent} /></div>
              </div>
            )}
          </div>

          <div className="grid grid-cols-1 gap-3 md:grid-cols-3">
            <Field label="Movies folder (Radarr)" hint='Where new movies go. "Automatic" picks a folder containing "movie".'>
              <FolderSelect value={settings.radarrRootFolder} folders={test?.radarr.rootFolders} onChange={(v) => set('radarrRootFolder', v)} />
            </Field>
            <Field label="Series folder (Sonarr)" hint='"Automatic" picks a folder containing "series".'>
              <FolderSelect value={settings.sonarrRootFolder} folders={test?.sonarr.rootFolders} onChange={(v) => set('sonarrRootFolder', v)} />
            </Field>
            <Field label="Anime folder (Sonarr)" hint='Used for series Sonarr tags as Anime or that are originally Japanese.'>
              <FolderSelect value={settings.sonarrAnimeRootFolder} folders={test?.sonarr.rootFolders} onChange={(v) => set('sonarrAnimeRootFolder', v)} />
            </Field>
          </div>

          <div className="flex flex-col gap-2">
            <Label>Quality profiles offered in Stremio</Label>
            <p className="text-muted-foreground text-xs">
              {allProfiles.length === 0 ? 'Test the connections to list your profiles. ' : ''}None selected offers every profile.
            </p>
            <div className="grid grid-cols-1 gap-1 md:grid-cols-3">
              {allProfiles.map((p) => (
                <label key={p} className="flex items-center gap-2 text-sm">
                  <input type="checkbox" className="h-4 w-4" checked={settings.profiles.includes(p)} onChange={() => toggleProfile(p)} />
                  {p}
                </label>
              ))}
            </div>
          </div>
        </div>
      )}

      <div className="flex items-center gap-3 pt-3">
        <Button type="button" variant="outline" onClick={save} disabled={busy !== null}>
          {busy === 'save' ? <Loader2 className="mr-2 h-4 w-4 animate-spin" /> : <Save className="mr-2 h-4 w-4" />}
          Save download settings
        </Button>
        {message && <span className="text-muted-foreground text-sm">{message}</span>}
      </div>
    </fieldset>
  );
};
