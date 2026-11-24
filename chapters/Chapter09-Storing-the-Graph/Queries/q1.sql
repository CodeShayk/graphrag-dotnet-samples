WITH RECURSIVE
edges AS (                                   -- RELATED in both directions
    SELECT source_id AS a, target_id AS b, text_unit_ids FROM relationships WHERE kind = ''
    UNION ALL
    SELECT target_id, source_id, text_unit_ids FROM relationships WHERE kind = ''
),
walk AS (
    SELECT @vendorId::text AS entity_id, 0 AS depth,
           ARRAY[@vendorId::text] AS path, ARRAY[]::text[] AS last_units
    UNION ALL
    SELECT e.b, w.depth + 1, w.path || e.b, e.text_unit_ids
    FROM walk w
    JOIN edges e    ON e.a = w.entity_id
    JOIN entities n ON n.id = e.b AND n.type = 'SERVICE'
    WHERE w.depth < 2                        -- depth limit
      AND NOT (e.b = ANY (w.path))           -- cycle guard
),
reached AS (
    SELECT w.entity_id, min(w.depth) AS hops,
           array_agg(DISTINCT u.document_id ORDER BY u.document_id) AS sources
    FROM walk w
    JOIN text_units u ON u.id = ANY (w.last_units)
    WHERE w.depth > 0
    GROUP BY w.entity_id
)
SELECT s.name AS service, r.hops, team.name AS team, lead.name AS lead, r.sources
FROM reached r
JOIN entities s ON s.id = r.entity_id
LEFT JOIN relationships o ON o.target_id = s.id AND o.kind = 'OWNS'  AND o.valid_to IS NULL
LEFT JOIN entities team   ON team.id = o.source_id
LEFT JOIN relationships l ON l.target_id = s.id AND l.kind = 'LEADS' AND l.valid_to IS NULL
LEFT JOIN entities lead   ON lead.id = l.source_id
ORDER BY r.hops, service;
