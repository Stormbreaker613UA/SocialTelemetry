import { useState } from 'react';

export type Theme = 'dark' | 'light';

export function Profile({ openSituation }: { openSituation: () => void }) {
  return (
    <div className="workspace-inner">
      <div className="page-header">
        <div className="page-header-copy">
          <p className="eyebrow">Your context</p>
          <h1>My Profile</h1>
        </div>
      </div>
      <div className="content-stack">
        <section className="panel profile-banner" aria-labelledby="profile-heading">
          <span className="avatar avatar-self avatar-large" aria-hidden="true" />
          <div className="profile-main"><h2 id="profile-heading">Your profile</h2></div>
        </section>
        <section className="section-block" aria-labelledby="situations-heading">
          <div className="section-heading">
            <h2 id="situations-heading">Recent journal entries</h2>
            <button className="text-link" type="button" onClick={openSituation}>Situation</button>
          </div>
          <div className="interaction-list" />
        </section>
      </div>
    </div>
  );
}

export function People() {
  const [mode, setMode] = useState<'grid' | 'list'>('grid');

  return (
    <div className="workspace-inner">
      <div className="directory-toolbar">
        <div className="page-header-copy">
          <p className="eyebrow">Your journal</p>
          <h1>People</h1>
        </div>
        <div className="page-actions">
          <button className="button" type="button" disabled>Manage groups</button>
          <button className="button button-primary" type="button" disabled>Add person</button>
        </div>
      </div>
      <div className="person-directory-tools">
        <label className="search-field directory-search">
          <svg aria-hidden="true" viewBox="0 0 20 20"><circle cx="8.8" cy="8.8" r="5.8" /><path d="m13.2 13.2 4 4" /></svg>
          <span className="sr-only">Search the People directory</span>
          <input type="search" placeholder="Name, alias, platform, or handle" disabled />
        </label>
        <label className="directory-filter">
          Sort<select disabled><option>Name</option><option>Recent interaction</option></select>
        </label>
        <label className="directory-filter">
          Favorites<select disabled><option>All people</option><option>Favorites only</option></select>
        </label>
        <label className="directory-filter">
          Group<select disabled><option>All groups</option></select>
        </label>
        <label className="directory-filter">
          Status<select disabled><option>Active</option><option>Archived</option><option>All</option></select>
        </label>
        <div className="directory-view-toggle" role="group" aria-label="People directory layout">
          <button className="directory-view-option" type="button" aria-pressed={mode === 'grid'} onClick={() => setMode('grid')}>Grid</button>
          <button className="directory-view-option" type="button" aria-pressed={mode === 'list'} onClick={() => setMode('list')}>List</button>
        </div>
      </div>
      <div className="empty-state"><strong>No profiles found</strong></div>
    </div>
  );
}

export function Situation({ advisorOpen, toggleAdvisor }: { advisorOpen: boolean; toggleAdvisor: () => void }) {
  return (
    <div className="workspace-inner narrow-content">
      <div className="page-header">
        <div className="page-header-copy">
          <div className="interaction-title-copy"><h1>Situation</h1></div>
        </div>
        <div className="page-actions">
          <button className="button button-subtle" type="button" aria-controls="advisor-panel" aria-expanded={advisorOpen} onClick={toggleAdvisor}>
            {advisorOpen ? 'Hide Follow-up' : 'Follow-up'}
          </button>
        </div>
      </div>
      <div className="content-stack">
        <section className="panel" aria-labelledby="participants-heading">
          <div className="panel-header"><h2 id="participants-heading">Participants</h2></div>
          <div className="panel-body"><span className="micro-copy">No linked people</span></div>
        </section>
        <section className="panel" aria-labelledby="notes-heading">
          <div className="panel-header"><h2 id="notes-heading">Original notes</h2></div>
        </section>
        <section className="panel evidence-panel" aria-labelledby="evidence-heading">
          <div className="panel-header"><h2 id="evidence-heading">Attachments &amp; evidence</h2></div>
          <div className="panel-body"><div className="empty-state"><strong>No saved attachments</strong></div></div>
        </section>
        <section className="analysis-stack" aria-labelledby="analysis-heading">
          <div className="section-heading"><h2 id="analysis-heading">Analysis</h2></div>
          <div className="empty-state"><strong>No analysis yet</strong></div>
        </section>
      </div>
    </div>
  );
}

export function GeneralAdvisor() {
  return (
    <div className="workspace-inner">
      <div className="page-header"><div className="page-header-copy"><h1>General Advisor</h1></div></div>
      <div className="general-empty-state">
        <div className="empty-state"><strong>No conversations yet</strong></div>
      </div>
    </div>
  );
}

const settingsSections = ['Appearance', 'AI & analysis', 'Privacy & storage', 'Audio'] as const;

export function Settings({ theme, setTheme }: { theme: Theme; setTheme: (theme: Theme) => void }) {
  const [section, setSection] = useState<(typeof settingsSections)[number]>('Appearance');

  return (
    <div className="workspace-inner narrow-content">
      <div className="page-header">
        <div className="page-header-copy">
          <p className="eyebrow">Preferences</p>
          <h1>Settings</h1>
        </div>
      </div>
      <div className="settings-grid">
        <nav className="settings-nav" aria-label="Settings categories">
          {settingsSections.map((label) => (
            <button key={label} type="button" aria-current={section === label ? 'page' : undefined} onClick={() => setSection(label)}>
              {label}
            </button>
          ))}
        </nav>
        <div className="settings-content">
          <section className="settings-section" aria-labelledby="settings-heading">
            <h2 id="settings-heading">{section}</h2>
            {section === 'Appearance' && (
              <div className="panel">
                <div className="setting-row">
                  <label className="setting-row-copy" htmlFor="color-theme"><strong>Color theme</strong></label>
                  <select className="setting-value" id="color-theme" value={theme} onChange={(event) => setTheme(event.currentTarget.value === 'light' ? 'light' : 'dark')}>
                    <option value="dark">Dark</option>
                    <option value="light">Light</option>
                  </select>
                </div>
              </div>
            )}
          </section>
        </div>
      </div>
    </div>
  );
}
