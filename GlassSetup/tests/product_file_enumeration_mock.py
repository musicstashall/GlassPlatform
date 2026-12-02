"""Exercise the real MSI file enumeration with mixed hashed/versioned rows."""
from pathlib import Path
import subprocess
import tempfile

repo = Path(__file__).resolve().parents[2]
s = (repo/'GlassSetup/src/InstallSupport/GlassProductInspect.cpp').read_text(encoding='utf-8')
start = s.index('struct FileCheck\n')
end = s.index('\n// Пользовательские каталоги OpenGlass', start)
structure = s[start:end]
start = s.index('bool EnumProductFiles(')
end = s.index('\n[[nodiscard]] bool HasPeExtension', start)
function = s[start:end]
cpp = r'''
#include <cassert>
#include <cwchar>
#include <cstring>
#include <string>
#include <vector>
#include <map>
#include <algorithm>
#include <iostream>
using DWORD=unsigned; using UINT=unsigned; using LONG=int; using MSIHANDLE=unsigned; using MSICONDITION=int;
#define _countof(a) (sizeof(a)/sizeof((a)[0]))
constexpr UINT ERROR_SUCCESS=0, ERROR_NO_MORE_ITEMS=259, ERROR_MORE_DATA=234;
constexpr int MSICONDITION_FALSE=0, MSICONDITION_TRUE=1, MSICONDITION_NONE=-1, MSICONDITION_ERROR=2;
struct Row {std::vector<std::wstring> values;};
std::vector<Row> files, hashes;
bool hasTable=true, failFetch=false; int active=0; size_t pos=0; std::map<unsigned,Row> records; unsigned nextHandle=10;
UINT MsiDatabaseOpenViewW(MSIHANDLE,const wchar_t* sql,MSIHANDLE* v){active=std::wstring(sql).find(L"FROM `MsiFileHash`")!=std::wstring::npos?2:1;*v=active;return 0;}
UINT MsiViewExecute(MSIHANDLE,MSIHANDLE){pos=0;return 0;}
UINT MsiViewFetch(MSIHANDLE view,MSIHANDLE* record){auto& rows=view==1?files:hashes;if(failFetch&&pos==1)return 5;if(pos>=rows.size())return ERROR_NO_MORE_ITEMS;*record=nextHandle++;records[*record]=rows[pos++];return 0;}
UINT MsiRecordGetStringW(MSIHANDLE record,UINT col,wchar_t* out,DWORD* size){auto& x=records[record].values.at(col-1);if(x.size()>=*size)return ERROR_MORE_DATA;std::wcscpy(out,x.c_str());*size=x.size();return 0;}
int MsiRecordGetInteger(MSIHANDLE record,UINT col){return std::stoi(records[record].values.at(col-1));}
void MsiViewClose(MSIHANDLE){} void MsiCloseHandle(MSIHANDLE h){records.erase(h);}
MSICONDITION MsiDatabaseIsTablePersistentW(MSIHANDLE,const wchar_t*){return hasTable?MSICONDITION_TRUE:MSICONDITION_NONE;}
std::wstring LongFileName(const wchar_t* raw){std::wstring s=raw;auto bar=s.find(L'|');return bar==s.npos?s:s.substr(bar+1);}
''' + structure + '\n' + function + r'''
int main(){
 files={{{L"guid-a",L"99",L"SHORT|ExplorerCompat.dll",L"GLASS_WINDOWS_BUILD >= 22000",L"file-a"}},
        {{L"guid-b",L"55",L"data.txt",L"",L"file-b"}}};
 hashes={{{L"file-b",L"1",L"2",L"3",L"4"}}};
 std::vector<FileCheck> out;
 assert(EnumProductFiles(1,out)); assert(out.size()==2);
 assert(out[0].fileName==L"ExplorerCompat.dll"&&!out[0].hasHash&&out[0].condition==L"GLASS_WINDOWS_BUILD >= 22000");
 assert(out[1].hasHash&&out[1].hash[0]==1&&out[1].hash[3]==4);
 hasTable=false;assert(EnumProductFiles(1,out)&&out.size()==2&&!out[1].hasHash);hasTable=true;
 failFetch=true;assert(!EnumProductFiles(1,out));failFetch=false;
 hashes.push_back(hashes[0]);assert(!EnumProductFiles(1,out));hashes.pop_back();
 files[0].values[2]=L"..\\unsafe.dll";assert(!EnumProductFiles(1,out));
 std::cout<<"PASS: all MSI files enumerated with optional hashes; partial queries fail closed\n";
}
'''
with tempfile.TemporaryDirectory() as d:
    path=Path(d)/'test.cpp'; exe=Path(d)/'test'; path.write_text(cpp,encoding='utf-8')
    subprocess.run(['g++','-std=c++17','-Wall','-Wextra','-Werror',str(path),'-o',str(exe)],check=True)
    subprocess.run([str(exe)],check=True)
