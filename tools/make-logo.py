"""Рисует логотип: «искра» с двумя стрелками переноса. Пишет Logo.xaml (для окна) и logo.txt (для make-icon.ps1)."""
import math, os, sys

def ray(a, r0, r1, w0, w1):
    """Луч: узкий у центра, шире и скруглён на конце."""
    pts = [(r0, -w0), (r1 - w1, -w1)] + [(r1 - w1 + w1 * math.cos(t), w1 * math.sin(t)) for t in [math.radians(d) for d in range(-75, 90, 15)]] + [(r1 - w1, w1), (r0, w0)]
    return turn(pts, a)

def arrow(a, r1, w, head, spread):
    neck = r1 - head
    return turn([(0, -w * .7), (neck, -w), (neck, -spread), (r1, 0), (neck, spread), (neck, w), (0, w * .7)], a)

def turn(pts, deg):
    c, s = math.cos(math.radians(deg)), math.sin(math.radians(deg))
    return [(50 + x * c - y * s, 50 + x * s + y * c) for x, y in pts]

def path(polys):
    return 'F1 ' + ' '.join('M' + ' L'.join('%.2f,%.2f' % p for p in q) + ' Z' for q in polys)

# Лучи нарочно неодинаковые, чтобы знак выглядел нарисованным от руки
full = [arrow(0, 49, 4.2, 15, 11), arrow(180, 49, 4.2, 15, 11)]
full += [ray(a, 0, r, 2.2, w) for a, r, w in [(33, 41, 3.9), (62, 44, 3.6), (91, 40, 4.1), (118, 45, 3.6), (148, 40, 3.9), (212, 43, 3.9), (241, 40, 3.6), (269, 46, 4.1), (299, 41, 3.6), (328, 44, 3.9)]]
small = [arrow(0, 50, 6.5, 20, 17), arrow(180, 50, 6.5, 20, 17)] + [ray(a, 0, 43, 4, 6) for a in (50, 90, 130, 230, 270, 310)]

root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
open(os.path.join(root, 'Logo.xaml'), 'w', encoding='utf-8', newline='\n').write(
    '<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">\n'
    '  <!-- Создано tools/make-logo.py -->\n  <Geometry x:Key="Logo">' + path(full) + '</Geometry>\n</ResourceDictionary>\n')
open(os.path.join(root, 'tools', 'logo.txt'), 'w', newline='\n').write(path(full) + '\n' + path(small) + '\n')
