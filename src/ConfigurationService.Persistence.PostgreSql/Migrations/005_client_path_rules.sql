-- ADR-0004 (e). CHECK ONLY: changes no data. Fails when stored data would make a snapshot unusable for the .NET client:
--   1. two ACTIVE key names that collide as .NET configuration paths ('.' = ':', case ignored, equal or one below the other);
--   2. stored values of ACTIVE json keys with an object that has an empty property name, a property name containing ':' or two names
--      that differ only by case.
-- Retired keys are not in snapshots and do not block. The message lists key names and counts, never values.
-- SQLSTATE CS005 marks the message as safe to show to the operator (MigrationRunner).
DO $$
DECLARE
    pairs      text;
    pair_count bigint;
    bad_keys   text;
    key_count  bigint;
    problems   text := '';
BEGIN
    WITH active AS (
        SELECT name::text AS name, replace(lower(name::text COLLATE "C"), '.', ':') AS path
        FROM config.key_definition
        WHERE retired_utc IS NULL
    ),
    colliding AS (
        SELECT a.name AS first_name, b.name AS second_name
        FROM active a
        JOIN active b ON (a.path = b.path AND a.name COLLATE "C" < b.name COLLATE "C") OR starts_with(b.path, a.path || ':')
    )
    SELECT string_agg(format('''%s'' and ''%s''', first_name, second_name), ', ' ORDER BY first_name COLLATE "C", second_name COLLATE "C"), count(*)
    INTO pairs, pair_count
    FROM colliding;

    IF pair_count > 0 THEN
        problems := format(' %s pair(s) of active keys collide as .NET configuration paths: %s. Retire one key of each pair, then run the migration again.',
            pair_count, pairs);
    END IF;

    WITH bad AS (
        SELECT d.name::text AS name, count(*) AS scopes
        FROM config.scoped_value v
        JOIN config.key_definition d ON d.id = v.definition_id
        WHERE d.retired_utc IS NULL
          AND d.value_type = 'json'
          AND EXISTS (
              SELECT 1
              FROM jsonb_path_query(v.value, 'strict $.**') AS n(node)
              -- the CASE keeps jsonb_object_keys away from non-objects whatever order the planner picks
              CROSS JOIN LATERAL (SELECT CASE WHEN jsonb_typeof(n.node) = 'object' THEN n.node ELSE '{}'::jsonb END AS obj) o
              WHERE EXISTS (SELECT 1 FROM jsonb_object_keys(o.obj) AS k(key) WHERE k.key = '' OR strpos(k.key, ':') > 0)
                 OR EXISTS (SELECT 1 FROM jsonb_object_keys(o.obj) AS k(key) GROUP BY lower(k.key) HAVING count(*) > 1)
          )
        GROUP BY d.name::text
    )
    SELECT string_agg(format('''%s'' (%s failing scope(s))', name, scopes), ', ' ORDER BY name COLLATE "C"), count(*)
    INTO bad_keys, key_count
    FROM bad;

    IF key_count > 0 THEN
        problems := problems || format(' %s active json key(s) hold values with unusable property names (empty, containing '':'' or differing only by case): %s. Correct those values or retire the keys, then run the migration again.',
            key_count, bad_keys);
    END IF;

    IF problems <> '' THEN
        RAISE EXCEPTION USING ERRCODE = 'CS005', MESSAGE = 'Migration 005 stopped, nothing was changed.' || problems;
    END IF;
END $$;
