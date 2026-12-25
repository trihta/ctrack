-- The language of the app: the server's default, which the admin can make the only one, and each person's own choice.
-- 'browser' follows the browser. Which languages exist is known to the app only (web/src/lang).
alter table app.system_settings
  add column language text not null default 'en' check (language = 'browser' or language ~ '^[a-z]{2}$'),
  add column language_forced boolean not null default false;
grant update (language, language_forced) on app.system_settings to ctrack_admin;

alter table app.user_preferences add column language text check (language = 'browser' or language ~ '^[a-z]{2}$');
