// Executed unchanged in Chromium and the native WebView2 fixture host.
window.runReaderChecks = async function(fixtureRoot) {
    let checks=0;
    const check=(condition,message)=>{checks++;if(!condition)throw new Error(message);};
    const settle=()=>new Promise(resolve=>setTimeout(resolve,180));
    const reader=window.siloReader;
    const options={url:fixtureRoot+'/unequal.epub',format:'epub',chapters:['OPS/short.xhtml','OPS/long.xhtml'],settings:{flow:'scrolled',spread:'none'},annotations:[]};
    await reader.open(options); await settle();
    const view=()=>document.querySelector('foliate-view');
    check(await reader.go('fraction:0.50'),'fraction navigation accepted');await settle();
    check(reader.snapshot().index===1,'unequal chapter sizes: half book must be long chapter');
    const cfi=reader.snapshot().location;check(cfi.startsWith('epubcfi('),'EPUB emits CFI');
    const originalRange=view().lastLocation.range;
    const originalText=originalRange.startContainer.textContent;
    await reader.chapter(0);await reader.go(cfi);await settle();
    check(reader.snapshot().index===1,'CFI restores correct chapter');
    check(view().lastLocation.range.startContainer.textContent===originalText,'CFI restores exact text node');
    const doc=view().renderer.getContents().find(item=>item.index===1).doc;
    check(window.__bookScriptExecuted!==true,'EPUB scripts cannot execute');
    const blockedImage=doc.createElement('img');
    const blocked=await new Promise(resolve=>{blockedImage.onload=()=>resolve(false);blockedImage.onerror=()=>resolve(true);blockedImage.src='https://reader-network.invalid/track';doc.body.append(blockedImage);setTimeout(()=>resolve(false),2000);});
    check(blocked,'EPUB external image blocked by inherited CSP');blockedImage.remove();
    const target=doc.getElementById('p50').firstChild, range=doc.createRange();range.setStart(target,13);range.setEnd(target,35);
    const selection=doc.getSelection();selection.removeAllRanges();selection.addRange(range);
    const annotation=reader.selection();check(annotation?.cfi?.startsWith('epubcfi('),'selection emits CFI range');
    const resolved=view().resolveCFI(annotation.cfi).anchor(doc);check(resolved.toString().trim()===annotation.text,'shared annotation resolves exact selected text');
    const {makeBook}=await import('/vendor/foliate-js/view.js');
    const independentBook=await makeBook(new File([await (await fetch(options.url)).blob()],'fixture.epub'));
    const independentView=document.createElement('foliate-view');await independentView.open(independentBook);
    const independentDoc=await independentBook.sections[1].createDocument();
    const independentRange=independentView.resolveCFI(annotation.cfi).anchor(independentDoc);
    check(independentRange.toString().trim()===annotation.text,'desktop annotation resolves in independent WebUI-compatible renderer');
    const webRange=independentDoc.createRange();webRange.selectNodeContents(independentDoc.getElementById('p60'));
    const webAnnotation=independentView.getCFI(1,webRange);
    check(await reader.go(webAnnotation),'independently generated WebUI CFI opens in desktop');
    independentView.close();independentBook.destroy();
    const styledBook=await makeBook(new File([await (await fetch(fixtureRoot+'/inline-styles.epub')).blob()],'inline-styles.epub'));
    const styledURL=await styledBook.sections[0].load();
    const markup=await (await fetch(styledURL)).text();
    const parsedChapter=new DOMParser().parseFromString(markup,'text/html');
    check(parsedChapter.doctype?.publicId==='-//W3C//DTD XHTML 1.0 Transitional//EN','HTML fallback preserves the legacy public doctype identifier');
    check(parsedChapter.doctype?.systemId==='http://www.w3.org/TR/xhtml1/DTD/xhtml1-transitional.dtd','HTML fallback preserves the legacy system doctype identifier');
    check(markup.includes('body > p'),'HTML chapter serialization preserves CSS child selectors');
    check(markup.includes('A & B'),'HTML chapter serialization preserves CSS ampersands');
    const cssFrame=document.createElement('iframe');
    cssFrame.setAttribute('sandbox','allow-same-origin');
    cssFrame.style.cssText='position:absolute;left:-10000px;top:-10000px;width:300px;height:300px';
    const cssLoaded=new Promise(resolve=>cssFrame.addEventListener('load',resolve,{once:true}));
    cssFrame.srcdoc=markup;document.body.append(cssFrame);
    try {
        await Promise.race([cssLoaded,new Promise((_,reject)=>setTimeout(()=>reject(new Error('Inline CSS frame did not load')),3000))]);
        const paragraph=cssFrame.contentDocument.getElementById('rule');
        check(cssFrame.contentWindow.getComputedStyle(paragraph).color==='rgb(17, 34, 51)','preserved child selector applies in native HTML frame');
        check(cssFrame.contentWindow.getComputedStyle(paragraph,'::after').content.includes('A & B'),'preserved CSS string applies in native HTML frame');
        check(window.__inlineStyleScriptExecuted!==true,'CSS serialization does not enable book scripts');
    } finally {cssFrame.remove();styledBook.destroy();}
    const cooperativeView=document.createElement('foliate-view');
    cooperativeView.book={sections:[{createDocument:async()=>new DOMParser().parseFromString('<html><body><p>'+ 'ordinary '.repeat(1500)+'</p></body></html>','text/html')}]};
    const controller=new AbortController();
    const clockDescriptor=Object.getOwnPropertyDescriptor(performance,'now');
    let clock=0;
    Object.defineProperty(performance,'now',{configurable:true,value:()=>clock+=26});
    const abortTimer=setTimeout(()=>controller.abort(),0);
    try {
        const results=[];
        for await(const result of cooperativeView.search({query:'missing',matchWholeWords:true,signal:controller.signal}))results.push(result);
        check(controller.signal.aborted,'native no-match search yields to cancellation on the time budget');
        check(results.length===0,'native cancelled search exposes no checkpoint or stale result');
    } finally {
        clearTimeout(abortTimer);
        if(clockDescriptor)Object.defineProperty(performance,'now',clockDescriptor);else delete performance.now;
    }
    await reader.annotations([{kind:'highlight',cfiRange:annotation.cfi,color:'#facc15'}]);
    check(await reader.go(annotation.cfi),'CFI range bookmark navigates');
    check(await reader.go('chapter:1;fraction:0.25'),'legacy chapter bookmark preserved');await settle();check(reader.snapshot().index===1,'legacy bookmark retains chapter');
    await reader.annotations([{kind:'highlight',location:'chapter:1;fraction:0.25',selectedText:'Paragraph 25.',color:'#facc15'}]);
    check(view().renderer.getContents().find(item=>item.index===1).overlayer.element.children.length>1,'legacy desktop highlight remains visible without rewriting stored location');
    const before=reader.snapshot().location;
    check(!await reader.go('unrecognized location'),'unknown location rejected');check(reader.snapshot().location===before,'unknown location does not jump');
    check(!await reader.go('chapter:999;fraction:0'),'out-of-range legacy rejected');
    reader.close();check(reader.snapshot()===null,'close stops progress');
    const canceled=reader.open(options);reader.close();check(await canceled===false,'close cancels in-flight open');check(reader.snapshot()===null,'canceled open cannot resurrect progress');
    const invalidRestore=await reader.open({...options,location:'unrecognized saved value'});
    check(invalidRestore===false && reader.snapshot()===null,'invalid restore remains recoverable and suppresses progress writes');
    check(await reader.chapter(1),'explicit chapter choice recovers invalid restore');check(reader.snapshot()!==null,'explicit recovery enables progress');
    await reader.open({...options,location:'fraction:invalid',progress:.5});await settle();check(reader.snapshot().index===1,'malformed fraction uses valid saved numeric progress like WebUI');
    await reader.open({...options,location:cfi});await settle();check(reader.snapshot().index===1,'reopen resumes CFI');
    await reader.open({url:fixtureRoot+'/four-pages.pdf',format:'pdf',settings:{spread:'none'}});await settle();
    check(reader.snapshot().count===4,'PDF has four observable pages');
    check(view().renderer.getAttribute('spread')==='none','fixed-layout renderer receives the single-page preference');
    const pdfDestination=JSON.stringify([{num:7,gen:0},{name:'Fit'}]);
    view().book.toc=[{label:'Fixture page three',href:pdfDestination}];
    check(await reader.go(pdfDestination),'PDF outline destination navigates through the actual book resolver');
    await settle();check(reader.snapshot().index===2,'PDF outline destination opens page three');
    check(await reader.go('chapter:0;fraction:0'),'legacy desktop PDF location opens at original beginning');
    await reader.chapter(2);await settle();const pdf=reader.snapshot();check(pdf.index===2,'PDF navigates page three');check(pdf.progress>0,'PDF emits progress');
    check(pdf.location.startsWith('epubcfi(')||pdf.location.startsWith('fraction:'),'PDF emits shared location');
    await reader.chapter(0);const pdfOk=await reader.go(pdf.location);await settle();check(reader.snapshot().index===2,'PDF bookmark restores page three '+JSON.stringify({pdf,pdfOk,current:reader.snapshot()}));
    reader.close();await reader.open({url:fixtureRoot+'/four-pages.pdf',format:'pdf',location:pdf.location,settings:{spread:'none'}});await settle();check(reader.snapshot().index===2,'PDF reopen resumes page three');
    // Highlights are drawn when a section's overlay appears, and only in the format they were made in.
    // The rectangles painted: an overlay's definitions and an empty highlight group show nothing.
    const marks=index=>view().renderer.getContents().find(item=>item.index===index)?.overlayer?.element.querySelectorAll('g[fill="#facc15"] > *').length??-1;
    const highlighted=async metadata=>{
        await reader.open({...options,fileFormat:'epub',annotations:metadata===undefined?[]:[{kind:'highlight',cfiRange:annotation.cfi,color:'#facc15',metadata}]});
        await reader.chapter(0);await settle();await reader.chapter(1);await settle();
        return marks(1);
    };
    const unmarked=await highlighted(undefined);
    check(await highlighted({format:'epub'})>unmarked,'a highlight of this format is drawn after a chapter change');
    check(await highlighted(null)>unmarked,'a highlight saved without a format is drawn');
    check(await highlighted({format:'pdf'})===unmarked,'a highlight of another format is not drawn');
    // A file that cannot follow the saved location opens at its fraction and stays "at opening" until the reader moves.
    const atOpening=()=>reader.snapshot().atOpening;
    // The reader reports where it is after its own scrolling: wait for that report rather than a fixed time.
    const reported=async()=>{for(let wait=0;wait<20&&!reader.snapshot();wait++)await settle();check(reader.snapshot()!==null,'the reader reported its position');};
    await reader.open({...options,fallback:.5});await settle();
    check(reader.snapshot().index===1&&atOpening()===true,'another file opens at the saved fraction');
    reader.appearance({flow:'scrolled',spread:'none',fontSize:150});await settle();await settle();
    check(atOpening()===true,'a layout change is not a move '+JSON.stringify(reader.snapshot()));
    await reader.next();await settle();await settle();
    check(atOpening()===false,'turning a page is a move');
    await reader.open({...options,location:'page:9',progress:.5,fallback:.5});await settle();
    check(reader.snapshot()?.index===1&&atOpening()===true,"another client's location opens at the saved fraction");
    await reader.open({...options,location:cfi,progress:.5,fallback:.5});await settle();
    check(atOpening()===false,'an exact place is not approximate');
    await reader.open({...options,fallback:0});await settle();await reported();
    // The short first chapter does not fill the window, so the position is what says "start", not the section.
    check(reader.snapshot().progress<.2&&atOpening()===true,'a finished book not yet shown opens at the start without saving '+JSON.stringify(reader.snapshot()));
    await reader.chapter(1);await settle();
    check(atOpening()===false,'a chapter choice is a move');
    for(const flow of ['paginated','scrolled']) {
        await reader.open({url:fixtureRoot+'/four-pages.pdf',format:'pdf',fallback:.5,settings:{flow,spread:'none'}});await settle();await settle();await settle();
        check(atOpening()===true,flow+' PDF opening reports are not a move '+JSON.stringify(reader.snapshot()));
        reader.appearance({flow,spread:'none',margin:8});await settle();await settle();
        check(atOpening()===true,flow+' PDF layout change is not a move '+JSON.stringify(reader.snapshot()));
        await reader.chapter(0);await settle();await settle();
        check(atOpening()===false,flow+' PDF page choice is a move '+JSON.stringify(reader.snapshot()));
    }
    reader.close();
    return {epubCfi:cfi,annotationCfi:annotation.cfi,pdfLocation:pdf.location,pdfProgress:pdf.progress,checks};
};
