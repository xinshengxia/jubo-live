"""Render the distributable Fluent Glass overlay from its original artwork."""
from __future__ import annotations

import argparse
import io
from pathlib import Path
import xml.etree.ElementTree as ET
import resvg_py
from secondary_skins import build_secondary

from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parents[1]
S = 3
INK = "#FFFFFF"
DIM = "#A2A2A2"
ACCENT = "#FF8232"
SURFACE = "#202020"


def material(w, h, kind="body"):
    """Uniform Win11 surface; native startup glass replaces this exact color."""
    return Image.new('RGBA',(w,h),SURFACE)


def title_material(w=4096, h=36):
    """ModernZ-style overlay title bar: translucent black, darkest at top."""
    im = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    for y in range(h):
        t = y / max(1, h - 1)
        alpha = round(212 - 182 * t)
        d.line([(0, y), (w, y)], fill=(0, 0, 0, alpha))
    return im


def footer_material(w=4096, h=108):
    """ModernZ-style OSC fade: black at the bottom, fading toward the video."""
    im = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    d = ImageDraw.Draw(im)
    for y in range(h):
        t = y / max(1, h - 1)
        alpha = round(75 + 160 * t)
        d.line([(0, y), (w, y)], fill=(0, 0, 0, alpha))
    return im

def glyph(canvas, name, cx, cy, size, color, line=1.6):
    names={'play':'play','pause':'pause','prev':'skip-back','next':'skip-forward','back':'rotate-ccw','forward':'rotate-cw','folder':'folder-open','volume':'volume-2','mute':'volume-x','list':'list-video','fullscreen':'maximize','min':'minus','max':'square','restore':'copy','close':'x','more':'ellipsis','mini':'picture-in-picture-2','controls':'sliders-horizontal'}
    if name in names:
        svg=(ROOT/'assets'/'lucide'/(names[name]+'.svg')).read_text().replace('currentColor',color)
        if name in ('back','forward'):
            five = "<path d='M14 9h-4l-.4 2.5h2.5a1.8 1.8 0 1 1 0 3.6H9.5' stroke-width='1.35'/>"
            svg = svg.replace('</svg>', five + '</svg>')
        icon=Image.open(io.BytesIO(resvg_py.svg_to_bytes(svg_string=svg,width=round(size*S),height=round(size*S)))).convert('RGBA')
        canvas.alpha_composite(icon,(round((cx-size/2)*S),round((cy-size/2)*S)))
        return


class Atlas:
    def __init__(self):
        self.im=Image.new("RGBA",(1536,1536))
        self.y=256
        self.items={}
        self.hires={}

    def button(self,name,w,h,icon=None,primary=False):
        y=self.y
        self.y+=h+5
        strip=Image.new("RGBA",(w*4*S,h*S))
        d=ImageDraw.Draw(strip)
        # ModernZ-style window controls: hover tints the glyph, no pill fill.
        hover_colors={'min':'#43CB44','max':'#F8BC3A','restore':'#F8BC3A','close':'#F45C5B'}
        for state in range(4):
            off=state*w
            if primary:
                fill=['#292929','#3B3B3B','#303030','#242424'][state]
            elif name=="close":
                fill=[None,"#C42B3C","#AD2333",None][state]
            else:
                fill=[None,"#3A3A3A","#303030",None][state]
            if name in hover_colors and state==1:
                fill=None
            if fill:
                d.rounded_rectangle(((off+1)*S,1*S,(off+w-2)*S,(h-2)*S),radius=(h/2 if primary else 6)*S,fill=fill)
            if primary:
                d.ellipse(((off+2)*S,2*S,(off+w-3)*S,(h-3)*S),outline=['#414141','#666666','#505050','#353535'][state],width=2*S)
            color=INK if state<3 else '#686868'
            if name in hover_colors and state==1:
                color=hover_colors[name]
            if icon:
                glyph(strip,icon,off+w/2,h/2,14 if name in ('min','max','restore','close') else 20,color)
        self.im.alpha_composite(strip.resize((w*4,h),Image.Resampling.LANCZOS),(0,y))
        self.hires[name]=strip
        self.items[name]=(0,y,w,h)
        return name

    def attrs(self,name):
        x,y,w,h=self.items[name]
        return f"ImageLeft='{x}' ImageTop='{y}' ImageWidth='{w}' ImageHeight='{h}' Width='{w}' Height='{h}'"


def generate(output):
    output.mkdir(exist_ok=True)
    a=Atlas()
    top=material(1024,36,"top")
    bottom=material(1024,108,"bottom")
    a.im.alpha_composite(top,(0,0))
    a.im.alpha_composite(bottom,(0,64))
    # Color sample pixels used by PotPlayer's text renderer.
    palette=[INK,DIM,ACCENT,"#152B3D"]
    for x,c in enumerate(palette):
        ImageDraw.Draw(a.im).point((1060+x,1455),fill=c)
    for name in ("min","max","restore","close"):
        a.button(name,46,34,name)
    a.button("more",36,36,"more")
    a.button("play",48,48,"play",True)
    a.button("pause",48,48,"pause",True)
    for name in ("prev","next","back","forward","folder","volume","mute","list","fullscreen","mini","controls"):
        a.button(name,36,36,name)
    # Time and volume tracks plus four-state slider thumbs.
    d=ImageDraw.Draw(a.im)
    for y,c in ((190,ACCENT),(208,"#464646"),(226,"#616161")):
        d.rounded_rectangle((0,y+7,127,y+8),radius=1,fill=c)
    for i in range(4):
        d.ellipse((160+i*16,190,169+i*16,199),fill=[ACCENT,'#D3F5FF','#79BDCE','#686868'][i])
    # The logo layer is rendered at native size by PotPlayer rather than
    # stretched to the client rectangle. Oversize it so idle fullscreen has no
    # unpainted right/bottom quadrants on large monitors.
    surface=material(4096,4096)
    surface.save(output/"FluentSurface.png")
    title_material().save(output/"FluentTitle.png")
    footer_material().save(output/"FluentFooter.png")
    logo_size=144
    logo_svg=(ROOT/'assets'/'logo'/'glass-orbit.svg').read_text(encoding='utf-8')
    logo_frames=[]
    for state in range(4):
        svg=logo_svg
        if state==1:
            svg=svg.replace('</svg>',"<rect x='48' y='48' width='160' height='160' rx='40' fill='white' fill-opacity='.07' stroke='white' stroke-opacity='.45' stroke-width='1.5'/></svg>")
        elif state==2:
            svg=svg.replace('</svg>',"<rect x='48' y='48' width='160' height='160' rx='40' fill='#080B20' fill-opacity='.16'/></svg>")
        frame=Image.open(io.BytesIO(resvg_py.svg_to_bytes(svg_string=svg,width=logo_size*S,height=logo_size*S))).convert('RGBA')
        if state==3:
            frame.putalpha(frame.getchannel('A').point(lambda value:round(value*.5)))
        logo_frames.append(frame)
    emblem=logo_frames[0].resize((logo_size,logo_size),Image.Resampling.LANCZOS)
    emblem.save(output/'FluentMark.png')
    # The centered vector mark remains the native Open button.
    a.items['open']=(0,a.y,logo_size,logo_size)
    # Slider cells are contiguous. PotPlayer advances exactly ThumbWidth for
    # each state; transparent padding belongs inside each 16x16 cell.
    sliders=Image.new('RGBA',(256,96))
    for y,color in ((0,ACCENT),(16,'#464646'),(32,'#616161')):
        svg=f"<svg xmlns='http://www.w3.org/2000/svg' width='128' height='16' viewBox='0 0 128 16'><path d='M 4 8 H 124' stroke='{color}' stroke-width='4' stroke-linecap='round'/></svg>"
        track=Image.open(io.BytesIO(resvg_py.svg_to_bytes(svg_string=svg,width=128*4,height=16*4))).convert('RGBA').resize((128,16),Image.Resampling.LANCZOS)
        sliders.alpha_composite(track,(0,y))
    for state,color in enumerate((ACCENT,'#FFB27A','#D9661F','#686868')):
        svg=f"<svg xmlns='http://www.w3.org/2000/svg' width='16' height='16'><circle cx='8' cy='8' r='6' fill='{color}'/></svg>"
        thumb=Image.open(io.BytesIO(resvg_py.svg_to_bytes(svg_string=svg,width=64,height=64))).convert('RGBA').resize((16,16),Image.Resampling.LANCZOS)
        sliders.alpha_composite(thumb,(16*state,64))
    sliders.save(output/'FluentSliders.png')
    high_atlas=a.im.resize((1536*S,1536*S),Image.Resampling.NEAREST)
    for name,strip in a.hires.items():
        high_atlas.paste(strip,(0,a.items[name][1]*S))
    for state,frame in enumerate(logo_frames):
        high_atlas.paste(frame,(logo_size*state*S,a.y*S))
    # PotPlayer treats button source cells as native-sized; ImageWidth does not
    # act as an independent SVG/viewBox scale. Supersample, then downsample once.
    high_atlas.resize((1536,1536),Image.Resampling.LANCZOS).save(output/'Fluent.png')
    small=emblem.resize((22,22),Image.Resampling.LANCZOS)
    small.save(output/"FluentMarkSmall.png")

    def button(name,cmd,position,tip,extra=''):
        return f"<Button Image='Fluent.png' {a.attrs(name)} CmdID='{cmd}' Tooltip='{tip}' {position} {extra} />"
    def label(text,pos,size=13,color=0,cmd=""):
        return f"<Label Image='Fluent.png' Text='{text}' CmdID='{cmd}' {pos} FontName='Microsoft YaHei UI' FontSize='{size}' ColorX='{1060+color}' ColorY='1455' VertAlignment='1' />"

    logo=f"""<Logo>
        <Static State='CMD_DEFAULT_LOGO' Align='Client' Image='FluentSurface.png' ImageLeft='0' ImageTop='0' ImageWidth='4096' ImageHeight='4096'>
        {button('open','ID_BASE_OPEN',"HoriCenter='1' VertCenter='1' OffsetTop='16'",'打开文件 (Ctrl+O)，也可拖入媒体文件')}
      </Static>
      <Static State='CMD_LOADING_LOGO' Align='Client' Image='FluentSurface.png' ImageLeft='0' ImageTop='0' ImageWidth='4096' ImageHeight='4096'>
        {label('正在打开…',"Width='320' Height='38' HoriCenter='1' VertCenter='1' HoriAlignment='1'",20)}
      </Static>
    </Logo>"""
    topxml=f"""<Static Image='FluentTitle.png' Align='Top' Height='36' ImageLeft='0' ImageTop='0' ImageWidth='4096' ImageHeight='36' IsTitleBar='1'>
        {label('',"Left='20' Top='0' Width='-180' Height='36'",13,0,'CMD_TITLE_MESSAGE')}
        {button('min','CMD_MIN_WINDOW',"Left='-140' Top='1'",'最小化')}
        {button('max','CMD_MAX_WINDOW',"Left='-94' Top='1'",'最大化')}
        {button('restore','CMD_RESTORE_WINDOW',"Left='-94' Top='1'",'还原')}
        {button('close','ID_APP_EXIT',"Left='-48' Top='1'",'关闭')}
      </Static>"""
    bottomxml=f"""<Static Image='FluentFooter.png' Align='Bottom' Height='108' ImageLeft='0' ImageTop='0' ImageWidth='4096' ImageHeight='108'>
        {label('',"Left='24' Top='0' Width='65' Height='28'",11,1,'CMD_CURRENTTIME_MESSAGE')}
        <Slider Image='FluentSliders.png' CmdID='CMD_TIMEBAR_CTRL' Left='98' Top='6' Width='-122' Height='16' ImageWidth='128' ImageHeight='16' ImageLeft='0' ImageTop='0' BackImageLeft='0' BackImageTop='16' AltImageLeft='0' AltImageTop='32' ThumbImageLeft='0' ThumbImageTop='64' ThumbWidth='16' ThumbHeight='16' LeftMargin='8' RightMargin='8' />
        {label('',"Left='-84' Top='0' Width='60' Height='28'",11,1,'CMD_TOTALTIME_MESSAGE')}
        {button('folder','ID_BASE_OPEN',"Left='20' Top='48'",'打开文件')}
        {button('mini','CMD_LOAD_SKIN_XML',"Left='68' Top='48'",'迷你',extra="String='AudioMini.xml'")}
        {button('controls','ID_CONTROL_BOX_WINDOW',"Left='112' Top='48'",'播放控制')}
        {button('prev','ID_PROCESS_PREV',"HoriCenter='1' Left='-112' Top='48'",'上一项')}
        {button('back','ID_PLAYBACK_5SEC_BACK',"HoriCenter='1' Left='-56' Top='48'",'后退 5 秒')}
        {button('play','CMD_MEDIA_PLAY',"HoriCenter='1' Top='42'",'播放')}
        {button('pause','CMD_MEDIA_PAUSE',"HoriCenter='1' Top='42'",'暂停')}
        {button('forward','ID_PLAYBACK_5SEC_FORW',"HoriCenter='1' Left='56' Top='48'",'前进 5 秒')}
        {button('next','ID_PROCESS_NEXT',"HoriCenter='1' Left='112' Top='48'",'下一项')}
        {button('volume','ID_AUDIO_MUTE',"Left='-240' Top='48' AutoVisible='-1'",'静音')}
        {button('mute','ID_AUDIO_MUTE',"Left='-240' Top='48' AutoVisible='1'",'取消静音')}
        <Slider Image='FluentSliders.png' CmdID='CMD_VOLUME_CTRL' Left='-197' Top='58' Width='78' Height='16' ImageWidth='128' ImageHeight='16' ImageLeft='0' ImageTop='0' BackImageLeft='0' BackImageTop='16' ThumbImageLeft='0' ThumbImageTop='64' ThumbWidth='16' ThumbHeight='16' LeftMargin='8' RightMargin='8' />
        {button('list','ID_PLAYLIST_WINDOW',"Left='-103' Top='48'",'播放列表')}
        {button('fullscreen','CMD_FULL_WINDOW',"Left='-60' Top='48'",'全屏')}
        {button('more','CMD_MAIN_MENU',"Left='-300' Top='48' VisParentMinWidth='1000'",'更多')}
      </Static>"""
    body=f"""<MainSkinArea WidthLimit='760' HeightLimit='260' Image='Fluent.png' AlphaMode='1' UseWindowFrame='0'>
    {logo}
    <Control>
      {topxml}
      {bottomxml}
      <Static Align='Client' Contain='CMD_VIDEO_WINDOW' />
    </Control>
  </MainSkinArea>"""
    (output/'FluentMain.xml').write_text(body,encoding='utf-8-sig',newline='\n')
    build_secondary(output,topxml,bottomxml,logo)
    validate(output,body)


def validate(src,main):
    root=ET.fromstring(main)
    for el in root.iter():
        if "Image" in el.attrib:
            assert (src/el.attrib["Image"]).is_file(), el.attrib["Image"]
    for e in root.iter():
        # All custom widgets inherit the Fluent sprite atlas unless explicitly set.
        if "ImageLeft" not in e.attrib or e.attrib.get("Image") not in (None,"Fluent.png"):
            continue
        x,y=int(e.attrib["ImageLeft"]),int(e.attrib["ImageTop"])
        w=int(e.attrib.get("ImageWidth",e.attrib.get("Width","1")))
        h=int(e.attrib.get("ImageHeight",e.attrib.get("Height","1")))
        assert x>=0 and y>=0 and x+w*(4 if e.tag=="Button" else 1)<=1536 and y+h<=1536, e.attrib
    print("Validated main XML, image references and sprite bounds")


if __name__=="__main__":
    p=argparse.ArgumentParser()
    p.add_argument("--output",type=Path,default=ROOT/'overlay')
    args=p.parse_args()
    generate(args.output)
