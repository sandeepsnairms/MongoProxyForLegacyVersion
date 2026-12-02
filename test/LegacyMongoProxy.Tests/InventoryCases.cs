namespace LegacyMongoProxy.Tests;

public static class InventoryCases
{
    public static IEnumerable<object[]> Commands =>
    [
        ["S01", "{buildInfo:1}", 0],
        ["S02", "{hello:1}", 0],
        ["S03", "{isMaster:1}", 0],
        ["S04", "{listDatabases:1}", 13],
        ["S05", "{listCollections:1,filter:{name:'items'}}", 0],
        ["S06", "{aggregate:'items',pipeline:[{$collStats:{count:{}}},{$limit:1}],cursor:{}}", 115],
        ["S07", "{listIndexes:'items',cursor:{}}", 0],
        ["S08", "{collStats:'items'}", 0],
        ["S09", "{count:'items',query:{_id:{$type:7}},maxTimeMS:600000}", 0],
        ["S10", "{aggregate:'items',pipeline:[{$match:{}},{$group:{_id:1,n:{$sum:1}}}],cursor:{},maxTimeMS:600000}", 0],
        ["S11", "{find:'items',filter:{_id:{$type:'long'}},projection:{_id:1},limit:1}", 0],
        ["S12", "{find:'items',filter:{},projection:{_id:1},sort:{_id:-1},limit:1}", 0],
        ["S13", "{find:'items',filter:{_id:{$gt:1}},projection:{_id:1},sort:{_id:1},skip:2,limit:1}", 0],
        ["S14", "{aggregate:'items',pipeline:[{$sample:{size:2}},{$project:{_id:1}}],cursor:{}}", 115],
        ["S15", "{find:'items',filter:{$and:[{n:{$gte:2}},{n:{$lt:9}}]},batchSize:2,noCursorTimeout:false}", 0],
        ["S16", "{find:'items',filter:{_id:{$in:[1,3,7]}},batchSize:2}", 0],
        ["S17", "{find:'items',filter:{},projection:{_id:1},skip:1,limit:100}", 0],
        ["S18-shape-only", "{find:'collections',filter:{_id:'fixture.items'},limit:1}", 0],
        ["S19", "{aggregate:'items',pipeline:[{$listSearchIndexes:{}}],cursor:{batchSize:1000}}", 115],
        ["S20-collection", "{aggregate:'items',pipeline:[{$changeStream:{fullDocument:'updateLookup'}}],cursor:{batchSize:500}}", 115],
        ["S20-server", "{aggregate:1,pipeline:[{$changeStream:{allChangesForCluster:true}}],cursor:{batchSize:500}}", 9],
        ["S21-read-fragment", "{find:'items',filter:{$or:[{_id:1,'nested.literal':'not executable'},{_id:2}]},limit:2}", 0],
        ["S22-unfiltered", "{aggregate:'items',pipeline:[{$sample:{size:2}}],cursor:{}}", 0],
        ["S22-filtered", "{aggregate:'items',pipeline:[{$match:{n:{$gt:1}}},{$sample:{size:2}}],cursor:{}}", 115],
        ["S23-await", "{getMore:123456789,collection:'items',batchSize:500,maxTimeMS:500}", 115],
        ["S23-ordinary-missing", "{getMore:123456789,collection:'items',batchSize:2}", 43],
        ["S24-missing", "{killCursors:'items',cursors:[123456789]}", 43],
        ["P31-user-expression", "{find:'items',filter:{$expr:{$gt:['$n',1]}}}", 115],
        ["P32-read-preference", "{find:'items',$readPreference:{mode:'secondary'}}", 115],
        ["P32-majority", "{find:'items',readConcern:{level:'majority'}}", 115],
        ["P35-sync-back", "{update:'items',updates:[{q:{_id:1},u:{_id:1},upsert:true,multi:false}]}", 115]
    ];
}
