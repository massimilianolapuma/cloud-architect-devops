-- One tenant's database of the product. {{app}} is the tenant's login. The tables of messages are the same in every
-- service; the platform's two logins, cad_list and cad_job, see identifiers and never a message's content.
create schema orders; create schema billing;

create table orders.orders (id uuid primary key, address text not null, status text not null, amount bigint not null check (amount > 0), version bigint not null);
create table orders.saga (
  id uuid primary key, kind text not null, version integer not null, step text not null, state text not null, due timestamptz not null,
  order_id uuid not null references orders.orders);
create unique index on orders.saga (order_id) where state in ('open', 'done'); -- one checkout for an order, unless it was cancelled
create table billing.order_copy (order_id uuid primary key, address text, status text, amount bigint, version bigint not null);
create table billing.ledger (seq bigint generated always as identity primary key, order_id uuid not null, amount bigint, event uuid not null);
create table billing.checkout (saga uuid primary key, order_id uuid not null, amount bigint not null check (amount > 0), credit text not null, invoice text not null);
create unique index on billing.checkout (order_id) where invoice = 'made'; -- one invoice for an order
create table billing.moves (seq bigint generated always as identity primary key, saga uuid not null, what text not null);

do $body$
declare s text;
begin
  foreach s in array array['orders', 'billing'] loop
    execute format($t$
      create table %1$I.outbox (
        seq     bigint generated always as identity primary key,
        id      uuid not null unique,   type    text not null,
        subject text not null,          version bigint not null,
        data    text check (octet_length(data) <= 60000),  -- emptied after 14 days
        sent_at timestamptz,            refused text,      -- the broker's reason
        tries   integer not null default 0, next_try timestamptz); -- a row that was refused waits
      create index on %1$I.outbox (tries, seq) where sent_at is null and refused is null;
      -- A content is written once, with its row; after that it is only emptied. Whoever may empty it may not put another
      -- in its place and have the relay send that as the service's own.
      create function %1$I.content_written_once() returns trigger language plpgsql as $f$
        begin raise exception 'the content of a message is only emptied, never replaced' using errcode = 'insufficient_privilege'; end $f$;
      create trigger content_written_once before update on %1$I.outbox for each row
        when (new.data is not null and new.data is distinct from old.data) execute function %1$I.content_written_once();
      create table %1$I.lease (one boolean primary key default true check (one), owner uuid, until timestamptz not null default '-infinity');
      insert into %1$I.lease default values;
      create table %1$I.inbox (
        source text, id uuid, receiver text, type text not null,
        first_seen timestamptz not null default now(), last_seen timestamptz not null default now(),
        result text,                    -- for a call: the id of what was made
        primary key (source, id, receiver));
      create table %1$I.set_aside (
        source text, id uuid, receiver text, type text not null,
        message text, reason text not null, since timestamptz not null default now(),
        settled text,                   -- who and why; then message is emptied
        primary key (source, id, receiver));
      -- A message with another tenant's mark: its id and source, nothing else. Not in set_aside, whose ids count as "had".
      create table %1$I.foreign_mark (source text, id uuid, seen timestamptz not null default now(), primary key (source, id));
      -- What the list asks: which receiver accepts which type, and since when. A row stays when a later release drops the type.
      create table %1$I.accepted (receiver text, type text, since timestamptz not null default now(), primary key (receiver, type));
      create view %1$I.outbox_ids as select seq, id, type, subject, version, sent_at, refused, data is not null as has_content from %1$I.outbox;
      create view %1$I.set_aside_ids as select source, id, receiver, type, reason, since, settled from %1$I.set_aside;
      grant usage on schema %1$I to {{app}}, cad_list, cad_job;
      grant select, insert, update, delete on all tables in schema %1$I to {{app}};
      grant select on %1$I.outbox_ids, %1$I.set_aside_ids, %1$I.inbox, %1$I.accepted to cad_list, cad_job;
      -- The approved Job: marks rows unsent, writes and renews ids, and cleans up. It empties a content; it cannot read one, nor write one (content_written_once).
      grant select (id, sent_at), update (sent_at, refused, data), delete on %1$I.outbox to cad_job;
      grant insert, update (last_seen), delete on %1$I.inbox to cad_job;
      grant select (since, settled), update (since), delete on %1$I.set_aside to cad_job;
    $t$, s);
  end loop;
end $body$;
