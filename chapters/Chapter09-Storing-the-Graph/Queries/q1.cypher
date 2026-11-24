MATCH (v:Entity {id: $vendorId})
MATCH p = (v)-[:RELATED*1..2]-(s:Entity)
WHERE all(n IN nodes(p)[1..] WHERE n.type = 'SERVICE')
  AND all(r IN relationships(p) WHERE r.kind = '')
WITH s, min(length(p)) AS hops, collect(last(relationships(p))) AS edges
UNWIND edges AS e
MATCH (d:Document)-[:HAS_CHUNK]->(u:TextUnit)
WHERE u.id IN e.textUnitIds
WITH s, hops, collect(DISTINCT d.id) AS sources
OPTIONAL MATCH (team:Entity)-[o:RELATED {kind: 'OWNS'}]->(s)
  WHERE o.validTo IS NULL
OPTIONAL MATCH (lead:Entity)-[l:RELATED {kind: 'LEADS'}]->(s)
  WHERE l.validTo IS NULL
RETURN s.name AS service, hops, team.name AS team, lead.name AS lead, sources
ORDER BY hops, service
