// Registers the loader the auth flow check runs under (see hooks.mjs).
import { register } from 'node:module';

register('./hooks.mjs', import.meta.url);
