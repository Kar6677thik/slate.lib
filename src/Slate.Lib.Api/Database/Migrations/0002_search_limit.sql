-- Postgres refuses a tsvector over 1 MB, and a valid note (up to 2 MiB) can produce one: a long list of distinct words or
-- numbers is enough. Then the whole insert fails, and with it every other note copied in the same transaction. The search
-- vector is now built by a function that falls back to the title and the first 100,000 characters of the body for such a
-- note, and to the title alone if even that is too much, so every note can always be stored.
create function slate_search_vector(title text, body text) returns tsvector
language plpgsql immutable parallel safe as $$
begin
    return setweight(to_tsvector('simple', coalesce(title, '')), 'A') ||
           setweight(to_tsvector('english', coalesce(body, '')), 'C');
exception when program_limit_exceeded then
    begin
        return setweight(to_tsvector('simple', coalesce(title, '')), 'A') ||
               setweight(to_tsvector('english', left(coalesce(body, ''), 100000)), 'C');
    exception when program_limit_exceeded then
        return setweight(to_tsvector('simple', left(coalesce(title, ''), 10000)), 'A');
    end;
end;
$$;

-- A generated column's expression can't be changed in place; dropping the column drops items_search with it.
alter table items drop column search;
alter table items add column search tsvector generated always as (slate_search_vector(title, body)) stored;
create index items_search on items using gin (search);
