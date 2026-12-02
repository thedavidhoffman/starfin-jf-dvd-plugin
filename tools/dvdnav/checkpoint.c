/* SPDX-License-Identifier: GPL-2.0-or-later
 * Starfin's private libdvdnav 7.0.0 checkpoint ABI. No native pointers, padding,
 * file handles or process timestamps are written to the checkpoint.
 * Call only with exclusive access to the VM, at a returned NAV packet.
 */
#include <stdint.h>
#include <string.h>
#include <sys/time.h>
#include "dvdnav/dvdnav.h"
#include "vm/decoder.h"
#include "vm/vm.h"
#include "vm/getset.h"
#include "dvdnav_internal.h"
#include <dvdread/ifo_read.h>

#define WORDS 120
#define SIZE (WORDS * 4)
static void put(uint8_t *b, int *n, uint32_t v) { for(int i=0;i<4;i++) b[(*n)++]=(uint8_t)(v>>(i*8)); }
static uint32_t get(const uint8_t *b,int *n) { uint32_t v=0;for(int i=0;i<4;i++)v|=(uint32_t)b[(*n)++]<<(i*8);return v; }
static uint32_t checksum(const uint8_t*b) { uint32_t v=2166136261u;for(int i=0;i<SIZE-4;i++)v=(v^b[i])*16777619u;return v; }

DVDNAV_API int starfin_checkpoint_version(void) { return 1; }
DVDNAV_API int starfin_checkpoint_disc_id(dvdnav_t*d,uint8_t*id) { return d && id && DVDDiscID(d->vm->dvd,id)==0; }

DVDNAV_API int starfin_checkpoint_save(dvdnav_t*d,uint8_t*b,int capacity,const uint8_t*id) {
 if(!d || !b || !id || capacity<SIZE || !d->started || d->vm->stopped || !d->vm->state.pgc)return 0;
 dvd_state_t*s=&d->vm->state;
 if(s->domain!=DVD_DOMAIN_VTSTitle && s->domain!=DVD_DOMAIN_VTSMenu && s->domain!=DVD_DOMAIN_VMGM)return 0;
 memset(b,0,SIZE);int n=0;put(b,&n,0x53464456);put(b,&n,1);memcpy(b+n,id,16);n+=16;
 for(int i=0;i<24;i++)put(b,&n,s->registers.SPRM[i]);
 struct timeval now;gettimeofday(&now,0);
 for(int i=0;i<16;i++){
  put(b,&n,s->registers.GPRM[i]);put(b,&n,s->registers.GPRM_mode[i]);
  int64_t age=0;if(s->registers.GPRM_mode[i]&1)age=(int64_t)(now.tv_sec-s->registers.GPRM_time[i].tv_sec)*1000000+now.tv_usec-s->registers.GPRM_time[i].tv_usec;
  if(age<0)return 0;
  put(b,&n,(uint32_t)age);put(b,&n,(uint32_t)((uint64_t)age>>32));
 }
 put(b,&n,s->domain);put(b,&n,s->vtsN);put(b,&n,s->pgcN);put(b,&n,s->pgN);put(b,&n,s->cellN);put(b,&n,s->cell_restart);
 // state.blockN lags by one VOBU at a returned NAV in libdvdnav 7.0.0.
 // Persist the NAV actually presented, not that stale internal resume offset.
 put(b,&n,d->vobu.vobu_start-d->position_current.cell_start);
 put(b,&n,s->rsm_vtsN);put(b,&n,s->rsm_blockN);put(b,&n,s->rsm_pgcN);put(b,&n,s->rsm_cellN);
 for(int i=0;i<5;i++)put(b,&n,s->rsm_regs[i]);
 n=SIZE-4;put(b,&n,checksum(b));return SIZE;
}

static int location(const pgc_t*p,int pg,int cell,int block) {
 return p && pg>=1 && pg<=p->nr_of_programs && cell>=1 && cell<=p->nr_of_cells && block>=0 &&
  (uint32_t)block<=p->cell_playback[cell-1].last_sector-p->cell_playback[cell-1].first_sector;
}

DVDNAV_API int starfin_checkpoint_restore(dvdnav_t*d,const uint8_t*b,int length) {
 // Restoration is transactional at the caller: use a fresh reader and discard
 // it on failure. Never restore into a live reader with stale cache/PCI state.
 if(!d || !b || length!=SIZE || d->started)return 0;
 int n=SIZE-4;if(get(b,&n)!=checksum(b))return 0;
 n=0;if(get(b,&n)!=0x53464456 || get(b,&n)!=1)return 0;
 uint8_t id[16];if(DVDDiscID(d->vm->dvd,id) || memcmp(id,b+n,16))return 0;n+=16;
 dvd_state_t s={0};
 for(int i=0;i<24;i++){uint32_t v=get(b,&n);if(v>65535)return 0;s.registers.SPRM[i]=v;}
 struct timeval now;gettimeofday(&now,0);
 for(int i=0;i<16;i++){
  uint32_t v=get(b,&n),m=get(b,&n);uint64_t age=get(b,&n);age|=(uint64_t)get(b,&n)<<32;
  if(v>65535 || m>1 || age>INT64_MAX/2)return 0;
  s.registers.GPRM[i]=v;s.registers.GPRM_mode[i]=m;
  // Freeze counter age while offline, then rebase against the new process clock.
  int64_t t=(int64_t)now.tv_sec*1000000+now.tv_usec-(int64_t)age;
  if(t<0)return 0;s.registers.GPRM_time[i].tv_sec=t/1000000;s.registers.GPRM_time[i].tv_usec=t%1000000;
 }
 s.domain=get(b,&n);s.vtsN=get(b,&n);s.pgcN=get(b,&n);s.pgN=get(b,&n);s.cellN=get(b,&n);s.cell_restart=get(b,&n);s.blockN=get(b,&n);
 s.rsm_vtsN=get(b,&n);s.rsm_blockN=get(b,&n);s.rsm_pgcN=get(b,&n);s.rsm_cellN=get(b,&n);
 for(int i=0;i<5;i++){uint32_t v=get(b,&n);if(v>65535)return 0;s.rsm_regs[i]=v;}
 if(s.domain!=DVD_DOMAIN_VTSTitle && s.domain!=DVD_DOMAIN_VTSMenu && s.domain!=DVD_DOMAIN_VMGM)return 0;
 int sets=d->vm->vmgi->vmgi_mat->vmg_nr_of_title_sets;
 // Before a title set is opened, video-manager navigation retains VTS -1.
 // Preserve it so the restored reader reports the original menu coordinates.
 int min_vts=s.domain==DVD_DOMAIN_VMGM ? -1 : 1;
 if(s.vtsN<min_vts || s.vtsN>sets || s.cell_restart<0)return 0;
 if(s.rsm_cellN){
  if(s.rsm_vtsN<1 || s.rsm_vtsN>sets || s.rsm_pgcN<1)return 0;
  ifo_handle_t*f=ifoOpen(d->vm->dvd,s.rsm_vtsN);if(!f)return 0;
  int valid=f->vts_pgcit && s.rsm_pgcN<=f->vts_pgcit->nr_of_pgci_srp && location(f->vts_pgcit->pgci_srp[s.rsm_pgcN-1].pgc,1,s.rsm_cellN,s.rsm_blockN);
  ifoClose(f);if(!valid)return 0;
 }
 if(s.vtsN>0 && !ifoOpenNewVTSI(d->vm,d->vm->dvd,s.vtsN))return 0;
 if(s.domain==DVD_DOMAIN_VTSTitle &&
    (s.registers.SPRM[4]<1 || s.registers.SPRM[4]>d->vm->vmgi->tt_srpt->nr_of_srpts ||
     !d->vm->vtsi->vts_ptt_srpt || s.registers.SPRM[5]<1 || s.registers.SPRM[5]>d->vm->vtsi->vts_ptt_srpt->nr_of_srpts))return 0;
 d->vm->state=s;if(!set_PGCN(d->vm,s.pgcN))return 0;s.pgc=d->vm->state.pgc;
 if(!location(s.pgc,s.pgN,s.cellN,s.blockN))return 0;
 d->vm->state=s;d->vm->stopped=0;d->vm->hop_channel=0;d->started=1;
 // Fresh VTS/cell/stream events reconstruct runtime caches and palettes.
 return 1;
}
