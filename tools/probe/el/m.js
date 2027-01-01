const{app,BrowserWindow}=require('electron');app.whenReady().then(()=>{const w=new BrowserWindow({x:0,y:0,width:900,height:640,autoHideMenuBar:true});w.loadFile(process.argv[process.argv.length-1])})
