const fs=require('node:fs'), assert=require('node:assert/strict');
const page=n=>fs.readFileSync(__dirname+'/../web/js/pages/'+n+'.js','utf8');
const storage=page('storage');
const find=storage.match(/const find = (async \(\) => \{[\s\S]*?\});\s*const r = S.copies/)[1];
(async()=>{
 const S={ticks:new Map([['old',{source:'duplicates'}],['large',{source:'large'}]])}, view=null;
 let api=async()=>({groups:[]}), failed=e=>{throw e};
 await eval('('+find+')')();
 assert.deepEqual([...S.ticks.keys()],['large'],'F10 stale selection');
 assert(storage.includes('The rest is locked. The reason is shown next to each file.'),'F12');
 assert(page('history').includes('New files inside a moved folder go back with the folder.'),'F6');
 console.log('Page checks passed');
})();