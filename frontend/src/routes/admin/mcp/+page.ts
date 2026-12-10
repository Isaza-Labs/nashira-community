import type { PageLoad } from './$types';

// The servers table (endpoint, method, auth, tools, status and six row actions) does
// not fit the default content column; the layout widens it for this page.
export const load: PageLoad = () => ({ wide: true });
