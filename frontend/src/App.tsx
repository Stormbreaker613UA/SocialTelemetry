import { useEffect, useRef, useState } from 'react';
import { People, Profile, Settings, Situation, GeneralAdvisor } from './Screens';
import type { Theme } from './Screens';

const viewLabels = {
  profile: 'My Profile',
  people: 'People Directory',
  situation: 'Situation',
  advisor: 'General Advisor',
  settings: 'Settings',
};

type View = keyof typeof viewLabels;

export function App() {
  const [view, setView] = useState<View>('profile');
  const [theme, setTheme] = useState<Theme>('dark');
  const [showAdvisor, setShowAdvisor] = useState(false);
  const workspace = useRef<HTMLElement>(null);
  const focusAfterNavigation = useRef(false);
  const advisorOpen = view === 'situation' && showAdvisor;

  function navigate(next: View) {
    if (next === view) return;
    focusAfterNavigation.current = true;
    setShowAdvisor(false);
    setView(next);
  }

  useEffect(() => {
    if (focusAfterNavigation.current) {
      workspace.current?.focus();
      focusAfterNavigation.current = false;
    }
  }, [view]);

  return (
    <div className="app" data-theme={theme}>
      <header className="topbar">
        <div className="brand">
          <span className="brand-mark" aria-hidden="true">
            <svg viewBox="0 0 24 24"><path d="M4 12h4l2.2-6L14 18l2.2-6H20" /></svg>
          </span>
          <span className="brand-name">Social<span>Telemetry</span></span>
        </div>
        <div className="topbar-context">
          <span className="context-divider" aria-hidden="true" />
          <span>{viewLabels[view]}</span>
        </div>
        <div className="topbar-actions">
          <span className="local-indicator"><span className="status-dot" aria-hidden="true" /> Local</span>
          <button
            className="icon-button top-settings"
            type="button"
            aria-label="Open settings"
            aria-current={view === 'settings' ? 'page' : undefined}
            title="Settings"
            onClick={() => navigate('settings')}
          >
            <svg aria-hidden="true" viewBox="0 0 24 24">
              <path d="M12 8.8a3.2 3.2 0 1 0 0 6.4 3.2 3.2 0 0 0 0-6.4Z" />
              <path d="m19.4 13.5 1.1.8-1.3 2.3-1.3-.5a7.5 7.5 0 0 1-1.6.9l-.2 1.4h-2.7l-.3-1.4a7.5 7.5 0 0 1-1.6-.9l-1.3.5-1.3-2.3 1.1-.8a7.3 7.3 0 0 1 0-1.9l-1.1-.8 1.3-2.3 1.3.5a7.3 7.3 0 0 1 1.6-.9l.2-1.4h2.7l.3 1.4a7.5 7.5 0 0 1 1.6.9l1.3-.5 1.3 2.3-1.1.8a7.3 7.3 0 0 1 0 1.9Z" />
            </svg>
          </button>
        </div>
      </header>

      <div className={advisorOpen ? 'app-frame' : 'app-frame advisor-closed'}>
        <aside className="left-rail">
          <Navigation view={view} navigate={navigate} />
        </aside>
        <main className="workspace" tabIndex={-1} ref={workspace}>
          {view === 'profile' && <Profile openSituation={() => navigate('situation')} />}
          {view === 'people' && <People />}
          {view === 'situation' && (
            <Situation advisorOpen={advisorOpen} toggleAdvisor={() => setShowAdvisor(!showAdvisor)} />
          )}
          {view === 'advisor' && <GeneralAdvisor />}
          {view === 'settings' && <Settings theme={theme} setTheme={setTheme} />}
        </main>
        <aside id="advisor-panel" className="advisor-panel" aria-label="Follow-up" hidden={!advisorOpen}>
          {advisorOpen && (
            <div className="advisor-layout">
              <div className="advisor-head">
                <div className="advisor-head-copy"><h2>Follow-up</h2></div>
                <button className="icon-button" type="button" aria-label="Close Follow-up" onClick={() => setShowAdvisor(false)}>
                  <svg aria-hidden="true" viewBox="0 0 20 20"><path d="m5 5 10 10M15 5 5 15" /></svg>
                </button>
              </div>
            </div>
          )}
        </aside>
      </div>
    </div>
  );
}

function Navigation({ view, navigate }: { view: View; navigate: (view: View) => void }) {
  const [favoritesOpen, setFavoritesOpen] = useState(true);
  const [groupsOpen, setGroupsOpen] = useState(true);

  return (
    <nav className="rail-navigation" aria-label="Main navigation" style={{ display: 'flex', flexDirection: 'column', minHeight: 0, flex: 1 }}>
      <div className="rail-head">
        <button className="my-profile-link" type="button" aria-current={view === 'profile' ? 'page' : undefined} onClick={() => navigate('profile')}>
          <span className="avatar avatar-self" aria-hidden="true" />
          <span className="nav-person-copy"><strong>My Profile</strong></span>
          <svg className="nav-chevron" aria-hidden="true" viewBox="0 0 16 16"><path d="m6 3 5 5-5 5" /></svg>
        </button>
        <div className="rail-section-heading"><span>People</span><span className="rail-description">Quick navigation</span></div>
        <label className="search-field rail-search">
          <svg aria-hidden="true" viewBox="0 0 20 20"><circle cx="8.8" cy="8.8" r="5.8" /><path d="m13.2 13.2 4 4" /></svg>
          <span className="sr-only">Quick search people</span>
          <input type="search" placeholder="Quick find a person..." disabled />
        </label>
      </div>
      <div className="rail-scroll">
        <button className="directory-link" type="button" aria-current={view === 'people' ? 'page' : undefined} onClick={() => navigate('people')}>
          <svg aria-hidden="true" viewBox="0 0 20 20"><path d="M3 5.5h14M3 10h14M3 14.5h14" /></svg>
          <span>People Directory</span>
        </button>
        <div className="rail-divider" aria-hidden="true" />
        <div className="rail-collections">
          <RailCollection name="Favorites" symbol="★" open={favoritesOpen} toggle={() => setFavoritesOpen(!favoritesOpen)} />
          <div className="rail-divider" aria-hidden="true" />
          <RailCollection name="Groups" symbol="▤" open={groupsOpen} toggle={() => setGroupsOpen(!groupsOpen)} />
        </div>
      </div>
      <div className="rail-bottom">
        <button className="rail-bottom-link" type="button" aria-current={view === 'advisor' ? 'page' : undefined} onClick={() => navigate('advisor')}>
          <span className="nav-icon advisor-nav-icon" aria-hidden="true">
            <svg viewBox="0 0 20 20"><path d="M3 4.5h14v9H9l-4 3v-3H3z" /><path d="M6.5 8h7M6.5 10.5h4.5" /></svg>
          </span>
          <span><strong>General Advisor</strong><small>Across your journal</small></span>
          <span className="nav-chevron" aria-hidden="true">›</span>
        </button>
      </div>
    </nav>
  );
}

function RailCollection({ name, symbol, open, toggle }: {
  name: 'Favorites' | 'Groups';
  symbol: string;
  open: boolean;
  toggle: () => void;
}) {
  const id = `navigation-${name.toLowerCase()}`;
  return (
    <section className="rail-collection">
      <div className="rail-collection-header">
        <button className="rail-collection-heading" type="button" aria-controls={id} aria-expanded={open} onClick={toggle}>
          <span className="rail-disclosure" aria-hidden="true">{open ? '⌄' : '›'}</span>
          <span className={name === 'Favorites' ? 'rail-favorite-icon' : 'rail-groups-icon'} aria-hidden="true">{symbol}</span>
          <span>{name}</span>
        </button>
      </div>
      <div className="rail-collection-items" id={id} hidden={!open}>
        <p className="micro-copy collection-empty">No {name.toLowerCase()} yet</p>
      </div>
    </section>
  );
}
