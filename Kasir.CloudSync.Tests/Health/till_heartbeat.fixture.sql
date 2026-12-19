-- Test fixture ONLY: the table and the two functions of dashboard migration 0094_till_heartbeat.sql
-- (cutover step 4, design A9), verbatim, so the alive signal can be proven against a real Postgres
-- without the dashboard's Supabase stack. What a bare Postgres cannot have is left out: row level
-- security, the policy, the grants, the comments, the banner view and the "drop function" that
-- replaces an earlier shape of the report function (there are no anon / authenticated /
-- service_role roles here, and the schema is new). The two things the banner function reads from
-- elsewhere in the dashboard, store_tz() and legacy_sync_state, are stubbed by the test.
-- Step4AlivePostgresTests runs these statements in a throw-away schema (every "public." becomes the
-- schema's name) and checks that they are still the dashboard's against the migration file when
-- KASIR_DASHBOARD_MIGRATION_0094 names it. TillHeartbeatFixtureTests checks, on every plain test
-- run, a fingerprint of the three statements; the dashboard's own tests hold the same fingerprint
-- of the migration, so a change on either side alone fails a build.

create table if not exists public.till_heartbeat (
  register_id     text        primary key
                    check (register_id ~ '^[A-Za-z0-9_-]{1,16}$'),
  is_test         boolean     not null default false,
  session_id      text        not null check (char_length(session_id) between 1 and 64),
  older_sessions  text[]      not null default '{}',
  seq             bigint      not null check (seq >= 0),
  started_at      timestamptz not null,
  last_seen_at    timestamptz not null,
  clean_close_at  timestamptz,
  unsent_count    integer     check (unsent_count >= 0),
  unsent_since    timestamptz,
  unsent_unknown_since    timestamptz,
  id_conflicts    integer     check (id_conflicts >= 0),
  conflicts_since timestamptz,
  conflicts_unknown_since timestamptz,
  clock_skew_s    bigint,
  app_version     text,
  constraint till_heartbeat_unsent_since_set
    check (coalesce((unsent_count > 0) = (unsent_since is not null), unsent_since is null)),
  constraint till_heartbeat_conflicts_since_set
    check (coalesce((id_conflicts > 0) = (conflicts_since is not null), conflicts_since is null))
);

create or replace function public.till_heartbeat_report(
  p_register_id  text,
  p_is_test      boolean,
  p_session_id   text,
  p_seq          bigint,
  p_closing      boolean,
  p_unsent       integer,
  p_unsent_stuck boolean,
  p_conflicts    integer,
  p_till_clock   timestamptz,
  p_app_version  text
)
returns text
language plpgsql
security definer
set search_path = public, pg_temp
as $$
declare
  v_now  constant timestamptz := now();
  v_reg  text := btrim(coalesce(p_register_id, ''));
  v_sess text := btrim(coalesce(p_session_id, ''));
  v_test boolean;
  v_skew bigint;
  v_ver  text := left(nullif(btrim(p_app_version), ''), 64);
  v_rows bigint;
begin
  if v_reg !~ '^[A-Za-z0-9_-]{1,16}$' then
    raise exception 'till_heartbeat_report: register id must be 1-16 letters, digits, - or _' using errcode = '22023';
  end if;
  if char_length(v_sess) not between 1 and 64 then
    raise exception 'till_heartbeat_report: session id must be 1-64 characters' using errcode = '22023';
  end if;
  if p_seq is null or p_seq < 0 then
    raise exception 'till_heartbeat_report: seq must be 0 or more' using errcode = '22023';
  end if;
  if p_unsent < 0 or p_conflicts < 0 then
    raise exception 'till_heartbeat_report: counts must be 0 or more' using errcode = '22023';
  end if;

  -- Register 99 is the test till under any spelling, whatever the till said.
  v_test := coalesce(p_is_test, false) or v_reg ~ '^0*99$';
  v_skew := case when p_till_clock is null or not isfinite(p_till_clock) then null
                 else round(extract(epoch from (p_till_clock - v_now)))::bigint end;

  insert into public.till_heartbeat as t
    (register_id, is_test, session_id, seq, started_at, last_seen_at, clean_close_at,
     unsent_count, unsent_since, unsent_unknown_since,
     id_conflicts, conflicts_since, conflicts_unknown_since, clock_skew_s, app_version)
  values
    (v_reg, v_test, v_sess, p_seq, v_now, v_now, case when coalesce(p_closing, false) then v_now end,
     p_unsent, case when p_unsent > 0 then v_now end, case when p_unsent is null then v_now end,
     p_conflicts, case when p_conflicts > 0 then v_now end, case when p_conflicts is null then v_now end,
     v_skew, v_ver)
  on conflict (register_id) do update set
    is_test         = excluded.is_test,
    session_id      = excluded.session_id,
    older_sessions  = case when t.session_id = excluded.session_id then t.older_sessions
                           else (array[t.session_id] || array_remove(t.older_sessions, excluded.session_id))[1:16] end,
    seq             = excluded.seq,
    started_at      = case when t.session_id = excluded.session_id then t.started_at
                           when t.clean_close_at is null and t.last_seen_at > v_now - interval '5 minutes' then t.started_at
                           else v_now end,
    last_seen_at    = v_now,
    clean_close_at  = case when coalesce(p_closing, false) then v_now end,
    unsent_count    = coalesce(p_unsent, t.unsent_count),
    unsent_since    = case
                        when p_unsent is null then t.unsent_since
                        when p_unsent = 0 then null
                        when t.unsent_since is null then v_now
                        when p_unsent_stuck is false then v_now
                        else t.unsent_since
                      end,
    unsent_unknown_since = case
                        when p_unsent is not null then null
                        else coalesce(t.unsent_unknown_since, v_now)
                      end,
    id_conflicts    = coalesce(p_conflicts, t.id_conflicts),
    conflicts_since = case
                        when p_conflicts is null then t.conflicts_since
                        when p_conflicts = 0 then null
                        when t.conflicts_since is null then v_now
                        else t.conflicts_since
                      end,
    conflicts_unknown_since = case
                        when p_conflicts is not null then null
                        else coalesce(t.conflicts_unknown_since, v_now)
                      end,
    clock_skew_s    = coalesce(v_skew, t.clock_skew_s),
    app_version     = coalesce(excluded.app_version, t.app_version)
  where (t.session_id = excluded.session_id and excluded.seq > t.seq)
     or (t.session_id <> excluded.session_id
         and (not (excluded.session_id = any (t.older_sessions))
              or t.last_seen_at < v_now - interval '2 minutes'));

  get diagnostics v_rows = row_count;
  if v_rows > 0 then
    return 'accepted';
  end if;
  -- The row was not touched: say why (the till logs it). The stored run decides.
  if (select h.session_id from public.till_heartbeat h where h.register_id = v_reg) = v_sess then
    return 'ignored_old_seq';
  end if;
  return 'ignored_other_session';
end;
$$;

create or replace function public.till_alive_banner(p_now timestamptz default now())
returns table (
  register_id     text,
  is_test         boolean,
  last_seen_at    timestamptz,
  started_at      timestamptz,
  clean_close_at  timestamptz,
  unsent_count    integer,
  unsent_since    timestamptz,
  unsent_unknown_since    timestamptz,
  id_conflicts    integer,
  conflicts_since timestamptz,
  conflicts_unknown_since timestamptz,
  clock_skew_s    bigint,
  app_version     text,
  reported_today  boolean,
  closed_cleanly  boolean,
  is_silent       boolean,
  is_unsent       boolean,
  is_clash        boolean,
  is_counts_unknown boolean,
  is_never_reported boolean,
  severity        text,
  as_of           timestamptz
)
language sql
stable
set search_path = public, pg_temp
as $$
  with n as (
    select coalesce(p_now, now()) as t
  ),
  f as (
    select
      h.*,
      n.t as now_,
      (h.last_seen_at at time zone public.store_tz())::date = (n.t at time zone public.store_tz())::date
        as day_ok,
      h.clean_close_at is not null as closed,
      (n.t - h.last_seen_at) > interval '30 minutes' as silent_30,
      coalesce(h.unsent_count > 0 and (n.t - h.unsent_since) > interval '30 minutes'
               and (h.clean_close_at is not null or (n.t - h.started_at) > interval '2 minutes'), false) as unsent_30,
      coalesce(h.id_conflicts > 0, false) as clash,
      coalesce((coalesce(h.clean_close_at, n.t) - h.unsent_unknown_since) > interval '30 minutes', false)
        or coalesce((coalesce(h.clean_close_at, n.t) - h.conflicts_unknown_since) > interval '30 minutes', false) as unknown_30
    from public.till_heartbeat h
    cross join n
  ),
  r as (
    select
      f.*,
      (not f.is_test and f.day_ok and not f.closed and f.silent_30) as v_silent,
      (not f.is_test and f.unsent_30) as v_unsent,
      (not f.is_test and f.clash) as v_clash,
      (not f.is_test and f.day_ok and f.unknown_30) as v_unknown
    from f
  )
  select
    r.register_id, r.is_test, r.last_seen_at, r.started_at, r.clean_close_at,
    r.unsent_count, r.unsent_since, r.unsent_unknown_since,
    r.id_conflicts, r.conflicts_since, r.conflicts_unknown_since,
    r.clock_skew_s, r.app_version,
    r.day_ok,
    r.closed,
    r.v_silent,
    r.v_unsent,
    r.v_clash,
    r.v_unknown,
    false,
    case when r.v_silent or r.v_unsent or r.v_clash then 'red'
         when r.v_unknown then 'amber'
         else 'none' end,
    r.now_
  from r
  union all
  select
    null::text, false, (select max(h.last_seen_at) from public.till_heartbeat h where not h.is_test),
    null::timestamptz, null::timestamptz,
    null::integer, null::timestamptz, null::timestamptz,
    null::integer, null::timestamptz, null::timestamptz,
    null::bigint, null::text,
    false, false, false, false, false, false,
    true,
    'amber',
    n.t
  from n
  where coalesce((select s.legacy_sync_disabled from public.legacy_sync_state s where s.table_name = '__control__'), false)
    and not exists (
      select 1 from public.till_heartbeat h
       where not h.is_test
         and (h.last_seen_at at time zone public.store_tz())::date >= (n.t at time zone public.store_tz())::date - 2
    )
$$;
