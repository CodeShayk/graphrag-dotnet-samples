SELECT LEAST(source_id, target_id)    AS a,
       GREATEST(source_id, target_id) AS b,
       SUM(weight)                    AS w
FROM relationships
WHERE source_id <> target_id
  AND source_id <> ALL (@excluded)
  AND target_id <> ALL (@excluded)
GROUP BY 1, 2;
