# Desktop page and menu review, 2027-01-01

Compared with [official Silo main at 67a8785c8](https://github.com/Silo-Server/silo-server/tree/67a8785c8b271515448c850ee64d6d7381841b92/web/src) and Desktop Beta base `91d1f9b9c66bb18b758d9c92d67d2a6786869976`. The two directories below follow the upstream order, before permission, feature and plugin checks. Each row records a source comparison. Native evidence is listed separately. A registered page alone says nothing about its layout or the completeness of its data.

## Account journeys

- Compared `pages/AdminUsers.tsx`, `api/v2/adminUsers.ts`, `api/v2/accessGroups.ts` and `components/admin/users/adminUserList.ts` with the Desktop transport, workspace and list. The old list searched the first 25 records, with a separate exact lookup and a ten-page manual limit. Follow every continuation before applying local search, group filters, sorting and 25/50/100 row paging. An explicit identity link remains scoped until cleared.
- Exercise a synthetic account on a later page with its group on a later group page. Search by partial and mixed-case email, narrow to Books, open the account, return, clear, page, and retry after a broken continuation. Confirm the last complete list survives a transient error. No customer records are test inputs.
- Check wide table, compact cards, overflow actions, account permissions, signups link, sort indicators, page range, loading, empty and failure states. Check that a lost delete receipt leads to an account read and no second delete. The public device capability and signup status are optional display data. A pending probe must leave account actions usable.
- Traced other `useAdminUsers` consumers. Playback History and Subtitle Files stopped after five pages, so their filters now use the directory bound and data-backed options. Live TV settings and stream name resolution already follow cursors. Dashboard uses a separate bounded walk. Insights and Devices expose paging. Access Group member edits and History Import mappings use the separate configuration safety check (20 pages, 2,000 rows). Large configuration edits still require separate validation.
- Desktop limits a directory walk to 500 responses of up to 200 rows (100,000 total). Bad or repeating cursors and duplicate IDs are errors. Users refuses incomplete snapshots. The two read-only pickers disclose truncation at their ceiling. These bounds can differ from WebUI on exceptionally large or short-page responses.

## Verification and remaining differences

- With synthetic HTTP responses the unit test loads 1,100 accounts across 11 short pages. It checks trimmed mixed-case email, group and ungrouped filters, numeric order, and the projection used for searching. Separate negative tests reject duplicate identities and cyclic continuations.
- The published WinUI host at `b8f25f959` completed the Users exercise with 1,497 passing checks. Inspected the 560, 1280 and 1440 captures after changing the narrow action layout, sort indicator clearance and email column width. The fixture also exercises invitations, invite codes, details, role and capability changes, a suspended device check during a password reset and readback after a lost delete response.
- The Settings directory, translated search, tab, shell, icon and clear-search checks passed. The same suite later stopped in a collection dialog check, tracked separately. Desktop still confirms an add explicitly. WebUI also offers immediate membership toggles and inline creation.
- A subsequent combined build at `bc97be49e` passed 543 header checks across 51 Admin routes, including 1100, 1440 and 1920 pixel windows. Users passed all 1,497 checks again. Subtitle Files selected the uploader on the sixth page, applied the ID filter and cleared it. The combined build included separate collection dialog work.
- This review compared implementation and contracts with the pinned source and ran local native controls. No production account or live-server mutations were used. It does not certify pixel equality, every permission combination, platform-specific player controls, or every plugin, language, theme and screen size.

## Other routes and shared controls

Read `App.tsx` including nested routes, redirects, layouts and catch-alls. Its 131 path declarations include wrappers and aliases. The rows below group the destinations by the Desktop implementation to inspect.

| WebUI surface | Native destination or behavior | Review focus |
| --- | --- | --- |
| Login, OAuth completion, activation, signup, invite, reset, sign-in links, password choice | LoginPage, ActivateDevicePage, SignupPage, InviteClaimPage, PasswordRecoveryPage, ChoosePasswordPage | Browser handoff and return, auth state and link entry |
| Setup and ready | ServerSetupRequiredPage | Opens the WebUI wizard and rechecks server readiness. Native setup screens differ. |
| Household, profiles, taste, customize home | HouseholdSetupPage, ProfileSelectPage, TasteSeedPage, CustomizeHomePage | Profile scope and navigation |
| Home, catalog, library, legacy browse, search | HomePage, CatalogPage, LibraryPage, SearchPage | Empty states, result grouping and search entry |
| Item, person, box set, favorites, watchlist, history | ItemDetailPage, PersonDetailPage, BoxSetPage, FavoritesPage, WatchlistPage, HistoryPage | Detail entry, actions and back navigation |
| Collections, create, edit, legacy collection link | CollectionsPage, CollectionBrowsePage, CollectionEditorPage, SmartCollectionWizardPage | List, drill-in and editor entry |
| Requests, discover, studio, network, genre, title and legacy detail | RequestsPage, RequestBrowsePage, RequestDetailPage | Availability and destination parameters |
| Recommendations, section variants, calendar, notifications, issue list and detail | RecommendationsPage, RecommendationSectionPage, CalendarPage, NotificationsPage, IssuesPage, IssueDetailPage | List-to-detail and section identity |
| Watch, live, live watch, reader | Native player and controls, LivePage, EbookReaderPage | Native presentation and menus. Playback hardware and media behavior need independent verification. |
| Rooms hub, invite, room | WatchTogetherJoinPage, WatchTogetherRoomPage | Entry points. Multiple clients and live sync remain unverified. |
| Main sidebar, profile menu, plugins | MainWindow and PluginRoutePage | Main navigation, Admin and profile accessible names, expanded and pinned items. Server-specific plugin pages remain conditional. |
| Settings redirects | SettingsPage and shell | Appearance, theme editor, Plex webhooks and card overlays are legacy paths in WebUI. They do not add four sidebar items. |
| Admin detail routes | AdminRouteCatalog descendants and AdminTvNavigation record pages | Check users, groups, devices, restores, tasks, collections, plugins and Live editors beneath their lists. Legacy TV links resolve to Live while API requests retain the TV wire paths. |

## Admin directory

Matched the 51 ordered leaves in `lib/adminNavigation.ts` (including the Live topic) and `lib/adminSettingsSearch.ts` to the Desktop catalog, icons and registered page classes. Checked the English keywords and current control wording. The command palette now distinguishes Client Diagnostics from Server Log and finds settings such as STUN servers and default live TV buffer.

| WebUI path | Desktop page |
| --- | --- |
| `/admin` | `AdminDashboardPage` |
| `/admin/insights` | `AdminInsightsPage` |
| `/admin/logs` | `AdminLogsPage` |
| `/admin/diagnostics` | `AdminDiagnosticsPage` |
| `/admin/settings/logging` | `AdminLoggingSettingsPage` |
| `/admin/libraries` | `AdminLibrariesPage` |
| `/admin/collections` | `AdminCollectionsPage` |
| `/admin/sections` | `AdminHomeSectionsPage` |
| `/admin/subtitles` | `AdminSubtitlesPage` |
| `/admin/settings/library` | `AdminLibrarySettingsPage` |
| `/admin/autoscan/activity` | `AdminAutoscanActivityPage` |
| `/admin/autoscan` | `AdminAutoscanSourcesPage` |
| `/admin/settings/autoscan` | `AdminAutoscanSettingsPage` |
| `/admin/requests` | `AdminRequestsPage` |
| `/admin/requests/discover` | `AdminRequestsPage` |
| `/admin/settings/requests` | `AdminRequestsPage` |
| `/admin/issues` | `AdminIssuesPage` |
| `/admin/settings/issues` | `AdminIssueSettingsPage` |
| `/admin/users` | `AdminUsersPage` |
| `/admin/access-groups` | `AdminAccessGroupsPage` |
| `/admin/devices` | `AdminDevicesPage` |
| `/admin/history-import` | `AdminHistoryImportPage` |
| `/admin/history` | `AdminPlaybackHistoryPage` |
| `/admin/marker-history` | `AdminMarkerHistoryPage` |
| `/admin/nodes` | `AdminNodesPage` |
| `/admin/settings/playback` | `AdminPlaybackSettingsPage` |
| `/admin/live/channels` | `AdminTvChannelsPage` |
| `/admin/live/sources` | `AdminTvSourcesPage` |
| `/admin/live/collections` | `AdminTvCollectionsPage` |
| `/admin/settings/live-tv` | `AdminLiveTvSettingsPage` |
| `/admin/downloads` | `AdminPreparedFilesPage` |
| `/admin/settings/downloads` | `AdminDownloadSettingsPage` |
| `/admin/settings/general` | `AdminGeneralSettingsPage` |
| `/admin/settings/appearance` | `AdminAppearanceSettingsPage` |
| `/admin/settings/storage` | `AdminStorageSettingsPage` |
| `/admin/settings/search` | `AdminSearchSettingsPage` |
| `/admin/settings/network-access` | `AdminNetworkAccessSettingsPage` |
| `/admin/tasks` | `AdminScheduledTasksPage` |
| `/admin/maintenance` | `AdminMaintenancePage` |
| `/admin/backups` | `AdminBackupsPage` |
| `/admin/settings/sign-in` | `AdminSignInSettingsPage` |
| `/admin/settings/security` | `AdminSecuritySettingsPage` |
| `/admin/api-keys` | `AdminApiKeysPage` |
| `/admin/policy` | `AdminPolicyPage` |
| `/admin/plugins` | `AdminPluginsPage` |
| `/admin/settings/providers` | `AdminProvidersPage` |
| `/admin/settings/email` | `AdminEmailSettingsPage` |
| `/admin/settings/notifications` | `AdminNotificationSettingsPage` |
| `/admin/settings/ai` | `AdminIntegrationsPage` |
| `/admin/recommendations` | `AdminIntegrationsPage` |
| `/admin/settings/compatibility` | `AdminIntegrationsPage` |

The two additional record-only Live registrations are `AdminTvChannelPage` and `AdminTvGuideSourcePage`. Availability and server-provided plugin items depend on the current session.

## Settings directory

Matched `lib/userSettingsNav.ts` against SettingsPage and MainWindow. Verified the order, icon names and local SVG assets for all 20 entries. The sidebar and overview share the same section mapping and search labels. Check translated and English search, role restrictions, request availability and API key creation versus management of existing keys. Desktop omits browser-only controls.

| WebUI path | Desktop section | Icon |
| --- | --- | --- |
| `/settings/playback` | `Playback` | `play` |
| `/settings/subtitle-appearance` | `Subtitles` | `subtitles` |
| `/settings/devices` | `Devices` | `monitor-smartphone` |
| `/settings/interface` | `Interface` | `panel-top` |
| `/settings/title-pages` | `TitlePages` | `clapperboard` |
| `/settings/accessibility` | `Accessibility` | `eye` |
| `/settings/home-screen` | `HomeScreen` | `layout-dashboard` |
| `/settings/libraries` | `Libraries` | `library` |
| `/settings/personalize` | `Personalize` | `sparkles` |
| `/settings/requests` | `Requests` | `bookmark` |
| `/settings/connect-apps` | `ConnectApps` | `plug` |
| `/settings/api-keys` | `ApiKeys` | `key-round` |
| `/settings/watch-providers` | `WatchProviders` | `cloud` |
| `/settings/webhook-sync` | `WebhookSync` | `server` |
| `/settings/history-import` | `HistoryImport` | `clock` |
| `/settings/notifications` | `NotificationsSettings` | `bell` |
| `/settings/your-data` | `YourData` | `arrow-down-up` |
| `/settings/profiles` | `Profiles` | `users` |
| `/settings/account` | `Account` | `key-round` |
| `/settings/sessions` | `Sessions` | `shield-check` |
